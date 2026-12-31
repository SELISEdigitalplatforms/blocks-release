using Devops.DomainService.AnalyticsTool.Services.Sca;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using XUnitTest.TestDoubles;
using Xunit;

namespace XUnitTest.Devops.Deployment
{
    /// <summary>
    /// The build poller decides the deployment from fetch-source, build-push and deploy-app only. sonar-scan and
    /// sca-scan run beside them (onError: continue in the clone-build-push-deploy pipeline) and never decide it.
    /// CheckPodLogsAsync runs for real against scripted PipelineRun reads, on a fake clock.
    /// </summary>
    public class LogRetrievalPollerTests
    {
        private const string Run = "run-1";
        private const string Tenant = "tenant-1";
        private const string S = "Succeeded";
        private const string F = "Failed";
        private const string R = "Running";

        private readonly DeploymentServiceFactory _f = new();
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 30, 5, 54, 0, TimeSpan.Zero));
        private readonly DateTimeOffset _start;
        private readonly Mock<PipelineRunService> _runs;
        private readonly Queue<Snapshot> _script = new();
        private Snapshot _current = new(R, new());

        private readonly Build _build;
        private readonly List<TimeSpan> _waits = new();
        private readonly List<(TimeSpan At, string Status)> _repoStatuses = new();
        private readonly List<string> _buildStatuses = new();
        private readonly List<ConsumerMessage<PostBuildQueue>> _sent = new();
        private readonly List<(AnalysisReportKind Kind, string Status, string Message)> _ended = new();

        /// <summary>One read of the PipelineRun: its status and each TaskRun's status by pipeline task name.</summary>
        private sealed record Snapshot(string RunStatus, Dictionary<string, string> Tasks);

        public LogRetrievalPollerTests()
        {
            _start = _clock.GetUtcNow();
            _build = new Build
            {
                ItemId = "build-1",
                RepoId = "repo-1",
                ProjectId = Tenant,
                RepoName = "org/repo",
                Branch = "dev",
                PipelineRunName = Run,
                CreatedBy = "user-1",
                Events = new List<BuildEventResponse>(),
                SastReport = new SastReport { Status = AnalysisReportStatus.Pending, Attempts = 0 },
                ScaReport = new ScaReport { Status = AnalysisReportStatus.Pending, Attempts = 0 },
            };

            _f.BuildRepo.Setup(b => b.GetBuildByPipelineRunName(Run, Tenant)).ReturnsAsync(() => _build);
            _f.BuildRepo
                .Setup(b => b.UpdateBuildEvents(Run, It.IsAny<List<BuildEventResponse>>(), It.IsAny<string>(), It.IsAny<string>(), Tenant))
                .Callback<string, List<BuildEventResponse>, string, string, string>((_, events, _, status, _) =>
                {
                    _build.Events = events;
                    _buildStatuses.Add(status);
                })
                .Returns(Task.CompletedTask);
            _f.BuildRepo
                .Setup(b => b.TryEndPendingReport(It.IsAny<string>(), It.IsAny<AnalysisReportKind>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, AnalysisReportKind, string, string, string>((_, kind, status, message, _) => _ended.Add((kind, status, message)))
                .ReturnsAsync(_build);
            _f.RepoRepo.Setup(r => r.GetRepo("repo-1", Tenant)).ReturnsAsync(new Repo { ItemId = "repo-1" });
            _f.RepoRepo.Setup(r => r.UpdateRepo(It.IsAny<RepoUpdateRequest>(), Tenant))
                .Callback<RepoUpdateRequest, string>((u, _) => _repoStatuses.Add((Elapsed, u.LastDeploymentStatus)))
                .ReturnsAsync(true);
            _f.MessageClient.Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<PostBuildQueue>>()))
                .Callback<ConsumerMessage<PostBuildQueue>>(_sent.Add)
                .Returns(Task.CompletedTask);

            _runs = new Mock<PipelineRunService>(_f.Kubernetes.Object, _f.TokenRepo.Object, _f.Config, _f.Secret.Object, (IServiceScopeFactory)null!);
            _runs.Setup(r => r.GetPipelineRunStatusAsync(Run, It.IsAny<string>())).ReturnsAsync(() => NextRead());
            _runs.Setup(r => r.GetTaskRunLogsAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string taskRun, string _) => LogsOf(taskRun));
        }

        private TimeSpan Elapsed => _clock.GetUtcNow() - _start;

        /// <summary>Adds <paramref name="reads"/> identical reads; once the script runs out, the last read repeats.</summary>
        private void Then(int reads, string runStatus, params (string Task, string Status)[] tasks)
        {
            for (var i = 0; i < reads; i++)
            {
                _script.Enqueue(new Snapshot(runStatus, tasks.ToDictionary(t => t.Task, t => t.Status)));
            }
        }

        private PipelineRunStatus NextRead()
        {
            if (_script.Count > 0)
            {
                _current = _script.Dequeue();
            }
            return new PipelineRunStatus
            {
                Status = _current.RunStatus,
                Reason = _current.RunStatus,
                TaskRuns = _current.Tasks.Keys.Select(t => new TaskRunInfo { Name = t + "-run", TaskName = t }).ToList(),
            };
        }

        private TaskLogs LogsOf(string taskRun)
        {
            var task = taskRun[..^"-run".Length];
            var status = _current.Tasks[task];
            return new TaskLogs
            {
                TaskRunName = taskRun,
                PodName = task + "-pod",
                Status = status,
                Steps = new Dictionary<string, string> { ["step"] = $"{task} is {status}" },
            };
        }

        private LogRetrievalService Poller()
        {
            var service = new LogRetrievalService(new BuildAndRepoRepositories(_f.BuildRepo.Object, _f.RepoRepo.Object), _runs.Object,
                _f.MessageClient.Object, _f.Notification.Object, _f.DataGatewayRepo.Object, null!);
            service.Time = _clock;
            service.Delay = wait =>
            {
                _waits.Add(wait);
                _clock.Advance(wait);
                return Task.CompletedTask;
            };
            return service;
        }

        private IEnumerable<BuildEventResponse> Group(string group) => _build.Events.Where(e => e.EventGroup == group);

        private bool SentEvent(PipelineEventTypes type) => _sent.Any(m => m.Payload.PipelineEventType == type);

        // ---- the build that showed the bug (prod HRM, 2026-11-30) ----

        [Fact]
        public async Task DeploySucceededWhileSonarStillRuns_IsSucceededRightAway_AndSastKeepsItsOwnResult()
        {
            Then(3, R, ("fetch-source", R));
            Then(3, R, ("fetch-source", S), ("build-push", R), ("sonar-scan", R));
            Then(2, R, ("fetch-source", S), ("build-push", S), ("deploy-app", R), ("sonar-scan", R));
            Then(20, R, ("fetch-source", S), ("build-push", S), ("deploy-app", S), ("sonar-scan", R));
            Then(2, R, ("fetch-source", S), ("build-push", S), ("deploy-app", S), ("sonar-scan", F), ("sca-scan", R));
            Then(1, S, ("fetch-source", S), ("build-push", S), ("deploy-app", S), ("sonar-scan", F), ("sca-scan", S));

            await Poller().CheckPodLogsAsync(_build);

            // Decided on the first read that saw deploy-app succeed: the 9th read, 45 s in, with sonar-scan still running.
            _repoStatuses.Should().ContainSingle().Which.Should().Be((TimeSpan.FromSeconds(45), EventStatus.SUCCEEDED));
            _buildStatuses.Should().NotContain(EventStatus.FAILED);

            Group(EventGroups.Deploy).Should().Contain(e => e.EventType == EventTypes.EventFinished);
            Group(EventGroups.Sast).Should().ContainSingle(e => e.EventType == EventTypes.EventFailed)
                .Which.Message.Should().Contain("sonar-scan is Failed"); // the TaskRun's own result, not the deployment's
            Group(EventGroups.Sast).Should().NotContain(e => e.EventType == EventTypes.EventCancelled);

            // 5 s reads while the deployment was open, 30 s reads while only the scans were left.
            _waits.Take(9).Should().AllBeEquivalentTo(LogRetrievalService.PollInterval);
            _waits.Skip(9).Take(21).Should().AllBeEquivalentTo(LogRetrievalService.BackgroundPollInterval);

            _ended.Should().ContainSingle().Which.Should().Be((AnalysisReportKind.Sast, AnalysisReportStatus.NotRun, "The sonar-scan step did not succeed."));
            SentEvent(PipelineEventTypes.CaptureScaReport).Should().BeTrue();
            SentEvent(PipelineEventTypes.DeletePipeLine).Should().BeTrue();

            // The PipelineRun and its pods are kept for two hours after the poller ends, then deleted.
            _sent.Single(m => m.Payload.PipelineEventType == PipelineEventTypes.DeletePipeLine)
                .ScheduledEnqueueTimeUtc.Should().Be(_clock.GetUtcNow() + TimeSpan.FromHours(2));
        }

        // ---- clone, build or deploy failing ----

        [Theory]
        [InlineData("fetch-source")]
        [InlineData("build-push")]
        [InlineData("deploy-app")]
        public async Task AMainTaskFails_IsFailedRightAway_WhileSonarStillRuns_AndSonarIsNotStampedFailed(string failing)
        {
            var main = new[] { "fetch-source", "build-push", "deploy-app" };
            var before = main.TakeWhile(t => t != failing).Select(t => (t, S));
            var failed = before.Append((failing, F)).ToList();

            Then(2, R, failed.Append(("sonar-scan", R)).ToArray());             // Tekton lets the running scan finish
            Then(1, F, failed.Append(("sonar-scan", S)).ToArray());

            await Poller().CheckPodLogsAsync(_build);

            _repoStatuses.Should().ContainSingle().Which.Should().Be((TimeSpan.FromSeconds(5), EventStatus.FAILED));
            Group(EventGroups.Sast).Should().Contain(e => e.EventType == EventTypes.EventFinished);
            Group(EventGroups.Sast).Should().NotContain(e => e.EventType == EventTypes.EventFailed);
        }

        [Fact]
        public async Task NextTaskRunNotCreatedYet_IsNotTakenAsTheEnd()
        {
            // Between build-push finishing and deploy-app's TaskRun appearing, the old check counted the build as done.
            Then(15, R, ("fetch-source", S), ("build-push", S), ("sonar-scan", R));
            Then(3, R, ("fetch-source", S), ("build-push", S), ("deploy-app", R), ("sonar-scan", R));
            Then(1, S, ("fetch-source", S), ("build-push", S), ("deploy-app", S), ("sonar-scan", S));

            await Poller().CheckPodLogsAsync(_build);

            _repoStatuses.Should().ContainSingle().Which.Status.Should().Be(EventStatus.SUCCEEDED);
        }

        [Fact]
        public async Task RunEndsBeforeAnyTaskStarted_IsFailed_AndStopsAtOnce()
        {
            Then(1, F);

            await Poller().CheckPodLogsAsync(_build);

            _repoStatuses.Should().ContainSingle().Which.Status.Should().Be(EventStatus.FAILED);
            Elapsed.Should().Be(TimeSpan.FromSeconds(5));
            _ended.Select(e => (e.Kind, e.Status)).Should().BeEquivalentTo(new[]
            {
                (AnalysisReportKind.Sast, AnalysisReportStatus.NotRun),
                (AnalysisReportKind.Sca, AnalysisReportStatus.NotRun),
            });
        }

        // ---- the poller's own limit ----

        [Fact]
        public async Task ScanOutlivesThePoller_DeploymentStaysSucceeded_SastClosesAsCancelled_AndItsCaptureStillStarts()
        {
            Then(1, R, ("fetch-source", S), ("build-push", S), ("deploy-app", S), ("sonar-scan", R));

            await Poller().CheckPodLogsAsync(_build);

            Elapsed.Should().BeGreaterThanOrEqualTo(LogRetrievalService.MaxPollingDuration)
                .And.BeLessThan(LogRetrievalService.MaxPollingDuration + LogRetrievalService.BackgroundPollInterval);
            _repoStatuses.Should().ContainSingle().Which.Status.Should().Be(EventStatus.SUCCEEDED);
            _buildStatuses.Should().NotContain(EventStatus.FAILED);

            var sast = Group(EventGroups.Sast).ToList();
            sast.Last().EventType.Should().Be(EventTypes.EventCancelled);
            sast.Should().NotContain(e => e.EventType == EventTypes.EventFailed);

            SentEvent(PipelineEventTypes.CaptureSastReport).Should().BeTrue(); // the capture waits for the scan
            _ended.Should().NotContain(e => e.Kind == AnalysisReportKind.Sast);
            SentEvent(PipelineEventTypes.DeletePipeLine).Should().BeTrue();
        }

        [Fact]
        public async Task MainTaskStillRunningAtTheLimit_IsFailed()
        {
            Then(1, R, ("fetch-source", S), ("build-push", R));

            await Poller().CheckPodLogsAsync(_build);

            Elapsed.Should().BeGreaterThanOrEqualTo(LogRetrievalService.MaxPollingDuration);
            _repoStatuses.Should().ContainSingle().Which.Status.Should().Be(EventStatus.FAILED);
            _waits.Should().AllBeEquivalentTo(LogRetrievalService.PollInterval);
        }

        [Fact]
        public void TheLimitOutlastsThePipelineRunsOwnTimeouts()
        {
            var asset = FindRepoFile("Devops.DomainService", "Assets", "pipeline_fe_react_construct.yaml");
            var yaml = System.IO.File.ReadAllText(asset);
            TimeSpan Timeout(string key)
            {
                var m = System.Text.RegularExpressions.Regex.Match(yaml, key + @":\s*""(\d+)h(\d+)m(\d+)s""");
                m.Success.Should().BeTrue($"timeouts.{key} is set in {asset}");
                return new TimeSpan(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
            }

            var pipeline = Timeout("pipeline");
            var tasks = Timeout("tasks");

            LogRetrievalService.MaxPollingDuration.Should().BeGreaterThan(pipeline, "the poller must not give up on a run Tekton still lets go on");
            tasks.Should().BeLessThanOrEqualTo(pipeline);
            tasks.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(75), "the scan chain runs up to 60 minutes of unit tests, then sca-scan");
        }

        private static string FindRepoFile(params string[] parts)
        {
            for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var candidate = System.IO.Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
                if (System.IO.File.Exists(candidate)) return candidate;
            }
            throw new System.IO.FileNotFoundException(string.Join("/", parts));
        }

        // ---- the result table ----

        [Theory]
        [InlineData(R, null, null, null, R, R)]                       // clone running
        [InlineData("Pending", null, null, null, R, R)]
        [InlineData(F, null, null, null, R, F)]                       // clone failed
        [InlineData("Cancelled", null, null, null, R, F)]
        [InlineData(S, F, null, null, R, F)]                          // build failed
        [InlineData(S, "TaskRunTimeout", null, null, R, F)]
        [InlineData(S, S, F, null, R, F)]                             // deploy failed
        [InlineData(S, S, null, null, R, R)]                          // deploy's TaskRun not created yet
        [InlineData(S, S, R, R, R, R)]                                // deploy running
        [InlineData(S, S, "SomethingNew", null, R, R)]                // a status we do not know yet
        [InlineData(S, S, S, R, R, S)]                                // deployed, sonar still running
        [InlineData(S, S, S, F, R, S)]                                // deployed, sonar failed
        [InlineData(S, S, S, F, F, S)]                                // deployed; the run failed later (scans cut off)
        [InlineData(S, S, null, null, F, F)]                          // the run ended and deploy never ran
        [InlineData(S, R, null, null, "PipelineRunCancelled", F)]
        [InlineData(S, S, S, null, S, S)]
        public void ResolveDeploymentOutcome_UsesCloneBuildAndDeployOnly(
            string clone, string? build, string? deploy, string? sonar, string run, string expected)
        {
            var logs = new Dictionary<string, TaskLogs>();
            void Add(string task, string? status)
            {
                if (status is not null) logs[task] = new TaskLogs { Status = status };
            }
            Add("fetch-source", clone);
            Add("build-push", build);
            Add("deploy-app", deploy);
            Add("sonar-scan", sonar);

            LogRetrievalService.ResolveDeploymentOutcome(new PipelineRunStatus { Status = run }, logs).Should().Be(expected);
        }

        [Fact]
        public void ResolveDeploymentOutcome_UnreadableRun_IsNotDecided()
        {
            LogRetrievalService.ResolveDeploymentOutcome(null, new Dictionary<string, TaskLogs>()).Should().Be(EventStatus.RUNNING);
        }
    }
}
