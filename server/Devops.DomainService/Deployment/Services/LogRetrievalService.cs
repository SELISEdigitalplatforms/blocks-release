using Blocks.Genesis.Entities.Release;
using System.Diagnostics;
using System.Text;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Shared.Utilities;
using Devops.DomainService.Deployment.Models.Request;
using Blocks.Genesis;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.AnalyticsTool.Services.Capture;
using Devops.DomainService.AnalyticsTool.Services.Sca;
using System.Threading.Tasks;
using Devops.DomainService.DataGatewayDeployment.Services;
using Microsoft.Extensions.Logging;

namespace Devops.DomainService.Deployment.Services;

public class LogRetrievalService
{
    private readonly IBuildRepository _buildRepository;
    private readonly IRepoRepository _repoRepository;
    private readonly PipelineRunService _pipelineRunService;
    private readonly IMessageClient _messageClient;
    private readonly INotificationService _notificationService;
    private readonly IDataGatewayDeploymentRepository _dataGatewayDeploymentRepository;
    private readonly ILogger<LogRetrievalService> _logger;
    private readonly IBuildUsageReporter _usageReporter;

    /// <summary>How often the build poller reads the PipelineRun while clone, build and deploy are still open.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often it reads once clone, build and deploy have decided the deployment and only the background scans
    /// (sonar-scan, sca-scan) are left. They run for minutes, and every read refetches each task's full log and
    /// sends the step events again.
    /// </summary>
    internal static readonly TimeSpan BackgroundPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The PipelineRun's own limit (timeouts.pipeline, 90 minutes, in Assets/pipeline_fe_react_construct.yaml) plus a
    /// margin, so the poller never gives up on a run that Tekton still lets go on.
    /// </summary>
    internal static readonly TimeSpan MaxPollingDuration = TimeSpan.FromMinutes(95);

    /// <summary>Reads made after the PipelineRun has ended, so each step's last log lines are stored before the poller stops.</summary>
    private const int ReadsAfterRunEnded = 10;

    /// <summary>
    /// How long a PipelineRun (and its task pods) is kept once the poller has finished with it, before the scheduled
    /// DeletePipeLine message removes it.
    /// </summary>
    internal static readonly TimeSpan PipelineRunRetention = TimeSpan.FromHours(2);

    /// <summary>The background scan groups. They run beside the deployment with onError: continue and never decide it.</summary>
    private static readonly HashSet<string> ScanEventGroups = new() { EventGroups.Sast, EventGroups.Sca, EventGroups.Dast };

    /// <summary>How the poller waits between reads. Tests replace it so a 95-minute run takes no real time.</summary>
    internal Func<TimeSpan, Task> Delay { get; set; }

    /// <summary>The clock the poller measures elapsed time with. Tests replace it together with <see cref="Delay"/>.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    public LogRetrievalService(
                                BuildAndRepoRepositories repositories,
                                PipelineRunService pipelineRunService,
                                IMessageClient messageClient,
                                INotificationService notificationService,
                                IDataGatewayDeploymentRepository dataGatewayDeploymentRepository,
                                ILogger<LogRetrievalService> logger = null,
                                IBuildUsageReporter? usageReporter = null
                               )
    {
        _buildRepository = repositories.Builds;
        _repoRepository = repositories.Repos;
        _pipelineRunService = pipelineRunService;
        _messageClient = messageClient;
        _notificationService = notificationService;
        _dataGatewayDeploymentRepository = dataGatewayDeploymentRepository;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<LogRetrievalService>.Instance;
        _usageReporter = usageReporter ?? new NoOpBuildUsageReporter();
        Delay = wait => Task.Delay(wait, Time);
    }

    private async Task SendBuiltInAsync(string tenantId, string configurationName, IEnumerable<string?> userIds, IDictionary<string, object?> payload)
    {
        try { await _notificationService.SendBuiltInAsync(tenantId, configurationName, userIds, payload); }
        catch (Exception ex) { _logger.LogWarning(ex, "Built-in notification failed. config={ConfigurationName} tenant={TenantId} status={ErrorType}", configurationName, tenantId, ex.GetType().Name); }
    }

    /// <summary>
    /// Follows a build's PipelineRun in two phases. Until clone, build and deploy have decided the deployment
    /// (<see cref="ResolveDeploymentOutcome"/>) it reads every <see cref="PollInterval"/>; the moment they have, the
    /// build and repo get that result and the "build finished" notification goes out. After that it reads every
    /// <see cref="BackgroundPollInterval"/> only to store the background scans' own results, until the PipelineRun
    /// ends or <see cref="MaxPollingDuration"/> runs out.
    /// </summary>
    public async Task CheckPodLogsAsync(Build build)
    {
        var pipelineRunName = build.PipelineRunName;
        var namespaceName = CloudBuildConstants.NAMESPACE_NAME;
        var userId = build.CreatedBy;
        var tenantId = build.ProjectId;
        var startedAt = Time.GetTimestamp();
        int readsAfterRunEnded = 0;
        int iteration = 0;
        bool runEnded = false;
        string? outcome = null; // Succeeded or Failed once clone, build and deploy have decided the deployment.
        PipelineRunStatus? pipeLineStatus = null;
        Dictionary<string, TaskLogs> lastTaskLogs = new();
        await Delay(PollInterval);

        while (Time.GetElapsedTime(startedAt) < MaxPollingDuration)
        {
            var allTaskLogs = new Dictionary<string, TaskLogs>();
            iteration++;
            Console.WriteLine($"Iteration {iteration} for pipeline {pipelineRunName} | Elapsed: {Time.GetElapsedTime(startedAt).TotalMinutes:F2} minutes");
            try
            {
                pipeLineStatus = await _pipelineRunService.GetPipelineRunStatusAsync(pipelineRunName, namespaceName);

                if (pipeLineStatus is null)
                {
                    if (iteration > 20)
                    {
                        break;
                    }
                    await Delay(PollInterval);
                    continue;
                }
                foreach (var taskRun in pipeLineStatus.TaskRuns)
                {
                    var logs = await _pipelineRunService.GetTaskRunLogsAsync(taskRun.Name, namespaceName);
                    allTaskLogs[taskRun.TaskName] = logs;
                }

                var ended = PipeLineTaskConstants.TermialStatus.Contains(pipeLineStatus.Status);
                if (allTaskLogs.Count > 0)
                {
                    lastTaskLogs = allTaskLogs;
                    await MergeStepsPerTaskAsync(allTaskLogs, pipelineRunName, userId, tenantId);
                }
                else if (!ended)
                {
                    Console.WriteLine("No task logs found. Retrying after delay...");
                    await Delay(PollInterval);
                    continue;
                }

                if (outcome is null)
                {
                    var resolved = ResolveDeploymentOutcome(pipeLineStatus, allTaskLogs);
                    if (resolved != EventStatus.RUNNING)
                    {
                        outcome = resolved;
                        await UpdateDeploymentStatus(pipelineRunName, tenantId, outcome);
                    }
                }
                Console.WriteLine($"Pipeline run status: {pipeLineStatus.Status}, reason {pipeLineStatus.Reason}, deployment {outcome ?? EventStatus.RUNNING}");

                if (ended)
                {
                    // A run that ended before any task started has no logs left to wait for.
                    readsAfterRunEnded++;
                    if (allTaskLogs.Count == 0 || readsAfterRunEnded > ReadsAfterRunEnded)
                    {
                        Console.WriteLine($"PipelineRun {pipelineRunName} has ended. Stopping polling.");
                        runEnded = true;
                        break;
                    }
                    await Delay(PollInterval);
                    continue;
                }
                await Delay(outcome is null ? PollInterval : BackgroundPollInterval);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error polling logs for {pipelineRunName}: {ex.Message}");
                await Delay(PollInterval);
                continue;
            }
        }

        var timedOut = !runEnded && Time.GetElapsedTime(startedAt) >= MaxPollingDuration;
        if (outcome is null)
        {
            // The run ended, the PipelineRun could not be read, or the poller ran out of time, before clone, build
            // and deploy had all succeeded: the deployment did not happen.
            outcome = EventStatus.FAILED;
            await UpdateDeploymentStatus(pipelineRunName, tenantId, outcome);
        }
        await CloseOutUnfinishedScansAsync(pipelineRunName, tenantId, outcome);

        if (runEnded || (timedOut && pipeLineStatus is not null))
        {
            // Each scan's report follows its step: one that failed or never ran ends now, and one still running gets
            // a capture that waits for it.
            await StartReportCaptureAsync(build, pipeLineStatus!, lastTaskLogs);
        }
        else if (timedOut)
        {
            await EndPendingReportsAsync(build, AnalysisReportStatus.Failed, AnalysisReportUpdates.TimedOutMessage);
        }
        if (timedOut)
        {
            Console.WriteLine($"Pipeline {pipelineRunName} monitoring timed out after {MaxPollingDuration.TotalMinutes} minutes.");
        }

        try
        {
            PostBuildQueue postBuildQueue = new PostBuildQueue
            {
                ProjectKey = build.ProjectId,
                PipelineRunName = build.PipelineRunName,
                PipelineType = PipelineTypes.RepoDeployment,
                PipelineEventType = PipelineEventTypes.DeletePipeLine

            };
            await _messageClient.SendToConsumerAsync(new ConsumerMessage<PostBuildQueue> { ConsumerName = CloudBuildConstants.POST_BUILD_LISTENER, Payload = postBuildQueue, ScheduledEnqueueTimeUtc = Time.GetUtcNow().Add(PipelineRunRetention) });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to push data to queue for pipeline {pipelineRunName}: {ex.Message}");
        }
    }


    /// <summary>
    /// Run once when the poller stops on a finished pipeline: decides each saved report from its scan step
    /// (<c>sca-scan</c> for SCA, <c>sonar-scan</c> for SAST). A build without a <c>ScaReport</c> predates the saved
    /// reports and keeps today's single <c>RetrieveDependencyTrackId</c> message instead.
    /// </summary>
    internal async Task StartReportCaptureAsync(Build build, PipelineRunStatus pipelineStatus, IReadOnlyDictionary<string, TaskLogs> taskLogs)
    {
        if (build.ScaReport is null)
        {
            try
            {
                PostBuildQueue postBuildQueue = new PostBuildQueue
                {
                    ProjectKey = build.ProjectId,
                    PipelineRunName = build.PipelineRunName,
                    PipelineType = PipelineTypes.RepoDeployment,
                    PipelineEventType = PipelineEventTypes.RetrieveDependencyTrackId
                };
                await _messageClient.SendToConsumerAsync(new ConsumerMessage<PostBuildQueue> { ConsumerName = CloudBuildConstants.POST_BUILD_LISTENER, Payload = postBuildQueue, ScheduledEnqueueTimeUtc = DateTimeOffset.UtcNow.AddMinutes(10) });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to queue RetrieveDependencyTrackId for pipeline {PipelineRunName}.", build.PipelineRunName);
            }
        }
        else
        {
            await StartReportCaptureForKindAsync(build, AnalysisReportKind.Sca, "sca-scan", AnalysisReportUpdates.ScaFirstAttemptDelay, pipelineStatus, taskLogs);
        }

        if (build.SastReport is not null)
        {
            await StartReportCaptureForKindAsync(build, AnalysisReportKind.Sast, "sonar-scan", AnalysisReportUpdates.SastFirstAttemptDelay, pipelineStatus, taskLogs);
        }
    }

    private async Task StartReportCaptureForKindAsync(
        Build build, AnalysisReportKind kind, string step, TimeSpan firstAttemptDelay,
        PipelineRunStatus pipelineStatus, IReadOnlyDictionary<string, TaskLogs> taskLogs)
    {
        try
        {
            var notRun = ScanStepNotRunMessage(step, pipelineStatus, taskLogs);
            if (notRun is not null)
            {
                await AnalysisReportUpdates.EndPendingAsync(_buildRepository, _notificationService, _logger,
                    new AnalysisReportUpdates.PendingReportEnd(build.PipelineRunName, kind, AnalysisReportStatus.NotRun, notRun, build.ProjectId));
                return;
            }

            // Succeeded, still running, or not started on a running pipeline: the capture's readiness checks wait for the scan.
            await AnalysisReportUpdates.ScheduleCaptureAsync(_messageClient, build, kind, attempt: 1, DateTimeOffset.UtcNow + firstAttemptDelay);
        }
        catch (Exception ex)
        {
            // The report stays Pending and reads as Failed two hours after the build started.
            _logger.LogError(ex, "Could not start the {Kind} capture for pipeline {PipelineRunName}.", kind, build.PipelineRunName);
        }
    }

    /// <summary>
    /// The <c>NotRun</c> message for a scan step when the poller stops, or null when its capture should start. The step's
    /// state is its TaskRun status mapped through <see cref="PipeLineTaskConstants.StatusEventMapping"/>.
    /// </summary>
    internal static string? ScanStepNotRunMessage(string step, PipelineRunStatus pipelineStatus, IReadOnlyDictionary<string, TaskLogs> taskLogs)
    {
        if (taskLogs.TryGetValue(step, out var taskLog) && taskLog is not null)
        {
            var eventType = taskLog.Status is not null && PipeLineTaskConstants.StatusEventMapping.TryGetValue(taskLog.Status, out var mapped)
                ? mapped
                : null;
            return eventType is EventTypes.EventFailed or EventTypes.EventCancelled
                ? AnalysisReportUpdates.StepDidNotSucceed(step)
                : null;
        }

        return PipeLineTaskConstants.TermialStatus.Contains(pipelineStatus.Status)
            ? AnalysisReportUpdates.StepDidNotRun(step)
            : null;
    }

    /// <summary>Ends whichever saved reports of the build are still Pending (log poller timeout).</summary>
    internal async Task EndPendingReportsAsync(Build build, string status, string message)
    {
        var kinds = new List<AnalysisReportKind>();
        if (build.SastReport is not null) kinds.Add(AnalysisReportKind.Sast);
        if (build.ScaReport is not null) kinds.Add(AnalysisReportKind.Sca);

        foreach (var kind in kinds)
        {
            try
            {
                await AnalysisReportUpdates.EndPendingAsync(_buildRepository, _notificationService, _logger,
                    new AnalysisReportUpdates.PendingReportEnd(build.PipelineRunName, kind, status, message, build.ProjectId));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not end the {Kind} report of pipeline {PipelineRunName}.", kind, build.PipelineRunName);
            }
        }
    }

    public async Task<bool> MergeStepsPerTaskAsync(Dictionary<string, TaskLogs> allTaskLogs, string pipelineRunName, string userId, string tenantId)
    {
        try
        {
            Console.WriteLine($"MergeStepsPerTaskAsync merging allTaskLogs status for pipeline {pipelineRunName}.");

            Build build = await _buildRepository.GetBuildByPipelineRunName(pipelineRunName, tenantId);

            var results = build.Events ?? new List<BuildEventResponse>();
            foreach (var kvp in allTaskLogs)
            {
                string taskName = kvp.Key;
                TaskLogs taskLog = kvp.Value;
                bool isUpdated = false;
                var combinedLogsBuilder = new StringBuilder();
                var waitingLine = WaitingLine(taskLog.Status);

                if (taskLog.Steps != null)
                {
                    foreach (var step in taskLog.Steps)
                    {
                        // A pod that is not scheduled yet has no log to read: that read error is not the step's output.
                        if (waitingLine is not null && step.Value?.StartsWith(PipelineRunService.LogReadErrorPrefix, StringComparison.Ordinal) == true)
                        {
                            continue;
                        }
                        combinedLogsBuilder.AppendLine($"{step.Value}");
                    }
                }

                // A step whose pod has not started has no log of its own; say it has not started, so the user sees
                // that instead of nothing. Its real log replaces this line once the pod runs.
                if (waitingLine is not null)
                {
                    combinedLogsBuilder.AppendLine(waitingLine);
                }

                // Everything stored on the build and sent to users below is built from this one value.
                var sanitized = BuildLogSanitizer.Sanitize(combinedLogsBuilder.ToString());
                var combinedLogsMessage = sanitized.Text;
                if (string.IsNullOrWhiteSpace(combinedLogsMessage))
                {
                    continue;
                }
                PipeLineTaskConstants.EventGroupMapping.TryGetValue(taskName, out var pipelineRunEventGroup);

                // Users only see the replacement, so keep the real cause in the server log - once per build and
                // stage, not on every poll after the task has failed.
                if (sanitized.MatchedRule is not null
                    && !results.Any(e => e.EventGroup == (pipelineRunEventGroup ?? taskName) && e.Message == combinedLogsMessage))
                {
                    _logger.LogWarning(
                        "Build log of {PipelineRunName} task {TaskName} matched platform error rule '{Rule}' and was replaced for users. Original line: {OriginalLine}",
                        pipelineRunName, taskName, sanitized.MatchedRule.Contains, sanitized.MatchedLine);
                }
                PipeLineTaskConstants.StatusEventMapping.TryGetValue(taskLog.Status, out var pipelineRunEventType);
                if (waitingLine is not null)
                {
                    // Shown as the step's log, the only event text users see; the step reads as started.
                    pipelineRunEventType = EventTypes.Log;
                }

                Console.WriteLine($"EventGroup: TaskName: - {taskName} EventGroup: - {pipelineRunEventGroup ?? taskName}, TaskLog Status: - {taskLog.Status} EventType: {pipelineRunEventType ?? taskLog.Status}");

                foreach (var item in results)
                {

                    var effectiveEventGroup = string.IsNullOrEmpty(pipelineRunEventGroup) ? taskName : pipelineRunEventGroup;
                    var effectiveEventType = string.IsNullOrEmpty(pipelineRunEventType) ? taskLog.Status : pipelineRunEventType;

                    if (item.EventGroup == effectiveEventGroup && item.EventType == effectiveEventType)
                    {
                        item.Message = combinedLogsMessage;
                        item.LastUpdateDate = DateTime.Now;
                        isUpdated = true;
                        break;
                    }
                }
                if (!isUpdated)
                {
                    Console.WriteLine($"Adding new status for EventGroup: TaskName: - {taskName} EventGroup: - {pipelineRunEventGroup ?? taskName}, TaskLog Status: - {taskLog.Status} EventType: {pipelineRunEventType ?? taskLog.Status}");

                    if (pipelineRunEventType == EventTypes.Log)
                    {
                        if (!HasStartedAndRunningPipelineRunEvents(results, pipelineRunEventGroup, EventTypes.EventStarted))
                        {
                            results.Add(new BuildEventResponse
                            {
                                Id = Guid.NewGuid().ToString(),
                                BuildId = build.ItemId,
                                EventType = EventTypes.EventStarted,
                                Message = combinedLogsMessage,
                                EventGroup = string.IsNullOrEmpty(pipelineRunEventGroup) ? taskName : pipelineRunEventGroup,
                                CreatedAt = DateTime.UtcNow
                            });
                        }
                    }

                    if (pipelineRunEventType == EventTypes.EventFinished || pipelineRunEventType == EventTypes.EventFailed || pipelineRunEventType == EventTypes.EventCancelled)
                    {
                        if(!HasStartedAndRunningPipelineRunEvents(results, pipelineRunEventGroup, EventTypes.Log))
                        {
                            results.Add(new BuildEventResponse
                            {
                                Id = Guid.NewGuid().ToString(),
                                BuildId = build.ItemId,
                                EventType = EventTypes.Log,
                                Message = combinedLogsMessage,
                                EventGroup = string.IsNullOrEmpty(pipelineRunEventGroup) ? taskName : pipelineRunEventGroup,
                                CreatedAt = DateTime.UtcNow
                            });
                        }

                        foreach (var item in results)
                        {

                            var effectiveEventGroup = string.IsNullOrEmpty(pipelineRunEventGroup) ? taskName : pipelineRunEventGroup;
                            var effectiveEventType = string.IsNullOrEmpty(pipelineRunEventType) ? taskLog.Status : pipelineRunEventType;

                            if (item.EventGroup == effectiveEventGroup && item.EventType == EventTypes.Log)
                            {
                                item.Message = combinedLogsMessage;
                                break;
                            }
                        }
                    }

                    results.Add(new BuildEventResponse
                    {
                        Id = Guid.NewGuid().ToString(),
                        BuildId = build.ItemId,
                        EventType = string.IsNullOrEmpty(pipelineRunEventType) ? taskLog.Status : pipelineRunEventType,
                        Message = combinedLogsMessage,
                        EventGroup = string.IsNullOrEmpty(pipelineRunEventGroup) ? taskName : pipelineRunEventGroup,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }
            (string eventGroup, string buildStatus) = checkBuildEventName(results);
            await _buildRepository.UpdateBuildEvents(pipelineRunName, results, eventGroup, buildStatus, tenantId);
            var filteredResults = results.Where(x => EventGroups.EventGroupsList.Contains(x.EventGroup)).ToList();
            return await SendNotification(filteredResults, userId, tenantId, build.RepoId, buildStatus, pipelineRunName);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error deleting PipelineRun: {ex.Message}");
            return false;
        }
    }

    /// <summary>What a step shows while it has not started yet.</summary>
    internal const string WaitingToStartLine = "Waiting for this step to start";

    /// <summary>
    /// <see cref="WaitingToStartLine"/> while a step's TaskRun waits for its pod to run (Tekton's condition reason, as
    /// <see cref="PipelineRunService.GetTaskRunLogsAsync"/> reports it: no free node, no quota, or the pod still
    /// starting), otherwise null. Tekton starts such a TaskRun on its own once it can, so the build goes on; users
    /// only see that the step has not started, not why.
    /// </summary>
    internal static string? WaitingLine(string? taskRunStatus) =>
        taskRunStatus is "ExceededNodeResources" or "ExceededResourceQuota" or "Pending" ? WaitingToStartLine : null;

    public async Task<bool> SendNotification(List<BuildEventResponse> logArray, string userId, string tenantId, string repoId, string buildStatus, string pipelineRunName)
    {

        Console.WriteLine($"Sending Notification for {pipelineRunName}.");
        var userIdLists = (await _repoRepository.GetProjectPeopleList(tenantId)
                   ?? new List<string>())
        .Append(userId)
        .Distinct()
        .ToList();

        for (int i = 0; i< logArray.Count(); i++)
        {
            await _notificationService.NotifyPipeLineLogData(logArray[i], userIdLists, tenantId, repoId, buildStatus);
        }
        return true;
    }
    private (string a, string b) checkBuildEventName(List<BuildEventResponse> buildEventResponse)
    {
        if (buildEventResponse == null || buildEventResponse.Count == 0)
            return (EventNames.UNKNOWN, EventNames.UNKNOWN);

        if (buildEventResponse.Count > 0)
        {
            var priorityGroups = new List<string>
            {
                EventNames.DEPLOY,
                EventNames.BUILD,
                EventNames.CLONE,
                EventNames.PIPELINE
            };

            foreach (var group in priorityGroups)
            {
                var lastEvent = buildEventResponse
                    .Where(e => e.EventGroup == group)
                    .LastOrDefault();
                if (lastEvent == null)
                    continue;

                switch (lastEvent.EventGroup)
                {
                    case EventNames.PIPELINE:
                        return (EventNames.PIPELINE, EventStatus.STARTED);
                    case EventNames.CLONE:
                        {
                            if (lastEvent.EventType == EventTypes.EventFailed)
                            {
                                return (EventNames.CLONE, EventStatus.FAILED);
                            }
                            return (EventNames.CLONE, EventStatus.RUNNING);
                        }
                    case EventNames.BUILD:
                        {
                            if (lastEvent.EventType == EventTypes.EventFailed)
                            {
                                return (EventNames.BUILD, EventStatus.FAILED);
                            }
                            return (EventNames.BUILD, EventStatus.RUNNING);
                        }
                    case EventNames.DEPLOY:
                        {
                            if (lastEvent.EventType == EventTypes.EventFinished)
                            {
                                return (EventNames.DEPLOY, EventStatus.SUCCEEDED);
                            }
                            if (lastEvent.EventType == EventTypes.EventFailed)
                            {
                                return (EventNames.DEPLOY, EventStatus.FAILED);
                            }
                            return (EventNames.DEPLOY, EventStatus.RUNNING);
                        }
                    default:
                        return (EventNames.UNKNOWN, EventNames.UNKNOWN);
                }
            }
        }
        return (EventNames.UNKNOWN, EventNames.UNKNOWN);
    }

    /// <summary>
    /// The deployment's result, from the three tasks that make it: fetch-source, build-push and deploy-app, in that
    /// order. sonar-scan and sca-scan never count. Running means not decided yet, including while the next task's
    /// TaskRun has not been created.
    /// </summary>
    internal static string ResolveDeploymentOutcome(PipelineRunStatus? pipelineStatus, IReadOnlyDictionary<string, TaskLogs> taskLogs)
    {
        // The publish task only gets a TaskRun when the run was started with deployTarget=blob.
        var tasks = taskLogs.ContainsKey(PipeLineTaskConstants.BlobPublishTask)
            ? PipeLineTaskConstants.BlobPriorityTaskList
            : PipeLineTaskConstants.PriorityTaskList;
        foreach (var task in tasks)
        {
            var eventType = taskLogs.TryGetValue(task, out var taskLog) && taskLog?.Status is not null
                && PipeLineTaskConstants.StatusEventMapping.TryGetValue(taskLog.Status, out var mapped)
                ? mapped
                : null;

            if (eventType is EventTypes.EventFailed or EventTypes.EventCancelled)
            {
                return EventStatus.FAILED;
            }
            if (eventType != EventTypes.EventFinished)
            {
                // Not started, still running, or a status we do not know. Once the whole run has ended it never will.
                return pipelineStatus is not null && PipeLineTaskConstants.TermialStatus.Contains(pipelineStatus.Status)
                    ? EventStatus.FAILED
                    : EventStatus.RUNNING;
            }
        }
        return EventStatus.SUCCEEDED;
    }

    /// <summary>
    /// Stores the deployment's result on the build and the repo and sends the "build finished" notification.
    /// <paramref name="outcome"/> is Succeeded or Failed; anything else counts as Failed.
    /// </summary>
    public async Task UpdateDeploymentStatus(string pipelineRunName, string tenantId, string outcome)
    {
        Console.WriteLine("Updating DeploymentStatus of Repo");
        try
        {
            var finalStatus = outcome == EventStatus.SUCCEEDED ? EventStatus.SUCCEEDED : EventStatus.FAILED;
            var terminalEventType = ResolveTerminalEventType(finalStatus);

            Build build = await _buildRepository.GetBuildByPipelineRunName(pipelineRunName, tenantId);
            var events = build?.Events ?? new List<BuildEventResponse>();

            // A scan still running keeps going after the deployment is decided; it gets its own result later.
            CloseOutNonTerminalEventGroups(events, build?.ItemId, terminalEventType, group => !ScanEventGroups.Contains(group));

            var (lastEventGroup, _) = checkBuildEventName(events);
            await _buildRepository.UpdateBuildEvents(pipelineRunName, events, lastEventGroup, finalStatus, tenantId);

            if (build != null)
            {
                await UpdateRepoDeploymentStatusAsync(build.RepoId, tenantId, finalStatus);

                var succeeded = finalStatus == EventStatus.SUCCEEDED;
                var recipients = await NotificationService.ResolveRecipientsAsync(_repoRepository, _logger, tenantId, build.CreatedBy);
                await SendBuiltInAsync(tenantId, "release-build-finished", recipients,
                    NotificationService.BuildPayload("release-build-finished",
                        succeeded ? "Build finished" : "Build failed",
                        succeeded ? "The build and deployment succeeded." : "The build or deployment failed.", succeeded,
                        ("buildId", build.ItemId), ("repoId", build.RepoId), ("projectId", tenantId), ("status", finalStatus)));

                // Build minutes go to billing only for a decided deployment, never for an intermediate state.
                if (outcome is EventStatus.SUCCEEDED or EventStatus.FAILED)
                    await ReportBuildUsageAsync(build, tenantId, finalStatus);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error updating deploymentStatus for {pipelineRunName}: {ex.Message}");
        }
    }

    /// <summary>Stores the deployment's result on the repo, if it still exists, and locks its deploy target after a success.</summary>
    private async Task UpdateRepoDeploymentStatusAsync(string repoId, string tenantId, string finalStatus)
    {
        Repo repo = await _repoRepository.GetRepo(repoId, tenantId);
        if (repo == null)
            return;

        var repoUpdate = new RepoUpdateRequest()
        {
            RepoId = repo.ItemId,
            LastDeploymentStatus = finalStatus
        };
        await _repoRepository.UpdateRepo(repoUpdate, tenantId);
        // From the first success on, the user can no longer switch between static site and container.
        if (finalStatus == EventStatus.SUCCEEDED && !repo.DeployTargetLocked
            && !await _repoRepository.LockDeployTargetAsync(repo.ItemId, tenantId))
            Console.WriteLine($"The deploy target of repository {repo.ItemId} was not locked.");
    }

    /// <summary>Reports the build's minutes to billing; a failure is logged and never fails the status update.</summary>
    private async Task ReportBuildUsageAsync(Build build, string tenantId, string finalStatus)
    {
        try { await _usageReporter.BuildFinishedAsync(build, tenantId, finalStatus, Time.GetUtcNow()); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Build usage report failed. build={BuildId} tenant={TenantId} status={ErrorType}", build.ItemId, tenantId, ex.GetType().Name);
        }
    }

    private static string ResolveTerminalEventType(string finalStatus) =>
        finalStatus == EventStatus.SUCCEEDED ? EventTypes.EventFinished : EventTypes.EventFailed;

    /// <summary>
    /// When the poller stops, a scan step it never saw end - the run outlived the poller, or its TaskRun stopped being
    /// readable - closes as Cancelled: the poller stopped following it, which says nothing about the scan's result.
    /// </summary>
    internal async Task CloseOutUnfinishedScansAsync(string pipelineRunName, string tenantId, string outcome)
    {
        try
        {
            Build build = await _buildRepository.GetBuildByPipelineRunName(pipelineRunName, tenantId);
            var events = build?.Events;
            if (events is null)
            {
                return;
            }

            var before = events.Count;
            CloseOutNonTerminalEventGroups(events, build!.ItemId, EventTypes.EventCancelled, ScanEventGroups.Contains);
            if (events.Count == before)
            {
                return;
            }

            var (lastEventGroup, _) = checkBuildEventName(events);
            await _buildRepository.UpdateBuildEvents(pipelineRunName, events, lastEventGroup, outcome, tenantId);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error closing out the scan steps of {pipelineRunName}: {ex.Message}");
        }
    }

    private static void CloseOutNonTerminalEventGroups(
        List<BuildEventResponse> events,
        string? buildItemId,
        string terminalEventType,
        Func<string, bool> includeGroup)
    {
        var terminalTypes = new HashSet<string>
        {
            EventTypes.EventFinished,
            EventTypes.EventFailed,
            EventTypes.EventCancelled,
        };

        var groupsNeedingClose = events
            .GroupBy(e => e.EventGroup)
            .Where(g => includeGroup(g.Key) && !g.Any(e => terminalTypes.Contains(e.EventType)))
            .Select(g => new { EventGroup = g.Key, LastMessage = g.Last().Message })
            .ToList();

        foreach (var g in groupsNeedingClose)
        {
            events.Add(new BuildEventResponse
            {
                Id = Guid.NewGuid().ToString(),
                BuildId = buildItemId ?? string.Empty,
                EventType = terminalEventType,
                Message = g.LastMessage,
                EventGroup = g.EventGroup,
                CreatedAt = DateTime.UtcNow,
                LastUpdateDate = DateTime.UtcNow,
            });
        }
    }

    public bool HasStartedAndRunningPipelineRunEvents(List<BuildEventResponse> events, string pipelineRunEventGroup, string pipelineRunEventType)
    {
        var filtered = events
            .Where(e => e.EventGroup == pipelineRunEventGroup)
            .ToList();

        return filtered.Any(e => e.EventType == pipelineRunEventType);
    }

    public async Task CheckDataGatewayLog(string pipelineRunName, string tenantId)
    {
        var namespaceName = CloudBuildConstants.NAMESPACE_NAME;
        int pollingInterval = 5000;
        int maxPollingDuration = 1800000;
        var stopwatch = Stopwatch.StartNew();
        int eventFinishedCount = 0;
        int iteration = 0;
        await Task.Delay(pollingInterval);

        while (stopwatch.ElapsedMilliseconds < maxPollingDuration)
        {
            var allTaskLogs = new Dictionary<string, TaskLogs>();
            iteration++;
            Console.WriteLine($"Iteration {iteration} for pipeline {pipelineRunName} | Elapsed: {stopwatch.Elapsed.TotalMinutes:F2} minutes");
            try
            {
                PipelineRunStatus pipeLineStatus = await _pipelineRunService.GetPipelineRunStatusAsync(pipelineRunName, namespaceName);

                if (pipeLineStatus is null)
                {
                    if (iteration > 20)
                    {
                        break;
                    }
                    await Task.Delay(pollingInterval);
                    continue;
                }
                foreach (var taskRun in pipeLineStatus.TaskRuns)
                {
                    var logs = await _pipelineRunService.GetTaskRunLogsAsync(taskRun.Name, namespaceName);
                    allTaskLogs[taskRun.TaskName] = logs;
                }

                //Console.WriteLine($"Filtered task logs: {JsonConvert.SerializeObject(allTaskLogs, Formatting.Indented)}");
                if (allTaskLogs == null || !allTaskLogs.Any())
                {
                    Console.WriteLine("No task logs found. Retrying after delay...");
                    await Task.Delay(pollingInterval);
                    continue;
                }

                if (PipeLineTaskConstants.TermialStatus.Contains(pipeLineStatus.Status))
                {
                    Console.WriteLine($"All tasks reached a terminal state for pipeline {pipelineRunName}. Count {eventFinishedCount}.");
                    eventFinishedCount++;
                    if (eventFinishedCount > 10)
                    {
                        await _dataGatewayDeploymentRepository.UpdatePipelineStatusAsync(tenantId,pipelineRunName, pipeLineStatus.Status);
                        Console.WriteLine($"All tasks reached a terminal state for pipeline {pipelineRunName}. Count {eventFinishedCount} Stopping polling.");
                        break;
                    }
                }
                await Task.Delay(pollingInterval);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error polling logs for {pipelineRunName}: {ex.Message}");
                await Task.Delay(pollingInterval);
                continue;
            }
        }
        stopwatch.Stop();

        try
        {
            PostBuildQueue postBuildQueue = new PostBuildQueue
            {
                ProjectKey = tenantId,
                PipelineRunName = pipelineRunName,
                PipelineType = PipelineTypes.DataGatewayPipeline,
                PipelineEventType = PipelineEventTypes.DeletePipeLine

            };
            await _messageClient.SendToConsumerAsync(new ConsumerMessage<PostBuildQueue> { ConsumerName = CloudBuildConstants.POST_BUILD_LISTENER, Payload = postBuildQueue, ScheduledEnqueueTimeUtc = DateTimeOffset.UtcNow.Add(PipelineRunRetention) });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to push data to queue.");
        }
    }



}