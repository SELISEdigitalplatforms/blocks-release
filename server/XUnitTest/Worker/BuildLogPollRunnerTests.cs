using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Blocks.Genesis;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Models;
using Devops.DomainService.Shared.Utilities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Worker.Polling;
using Xunit;
using XUnitTest.Devops.Deployment;

namespace XUnitTest.Worker
{
    /// <summary>
    /// The runner that follows PipelineRuns outside the queue handler: hand-over returns at once, one follow per
    /// run, a cap on follows at once, and on shutdown every unfinished follow queued again under its context.
    /// Follows here are gates the test opens, so nothing polls a cluster.
    /// </summary>
    public sealed class BuildLogPollRunnerTests : IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private readonly DeploymentServiceFactory _f = new();
        private readonly Mock<IMessageClient> _messageClient = new();
        private readonly Mock<ILogger<BuildLogPollRunner>> _logger = new();
        private readonly List<(ConsumerMessage<PostBuildQueue> Message, string? TenantId)> _queuedAgain = new();
        private readonly List<Gate> _gates = new();
        private BuildLogPollRunner? _runner;

        public BuildLogPollRunnerTests()
        {
            _messageClient
                .Setup(m => m.SendToConsumerAsync(It.IsAny<ConsumerMessage<PostBuildQueue>>()))
                .Callback<ConsumerMessage<PostBuildQueue>>(m =>
                {
                    lock (_queuedAgain) _queuedAgain.Add((m, BlocksContext.GetContext()?.TenantId));
                })
                .Returns(Task.CompletedTask);
        }

        public void Dispose()
        {
            foreach (var gate in _gates) gate.Open();
            _runner?.Dispose();
            BlocksContext.ClearContext();
        }

        /// <summary>A follow that signals when it starts and ends when the test opens it.</summary>
        private sealed class Gate
        {
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Runs;

            public Task Started => _started.Task;
            public void Open() => _open.TrySetResult();

            public async Task Poll(LogRetrievalService service)
            {
                Interlocked.Increment(ref Runs);
                _started.TrySetResult();
                await _open.Task;
            }
        }

        private Gate NewGate()
        {
            var gate = new Gate();
            _gates.Add(gate);
            return gate;
        }

        private async Task<BuildLogPollRunner> StartedRunner(int maxConcurrentPolls = BuildLogPollRunner.DefaultMaxConcurrentPolls)
        {
            var services = new ServiceCollection();
            services.AddSingleton(_f.LogRetrievalService());
            var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

            _runner = new BuildLogPollRunner(scopes, _messageClient.Object, _logger.Object, maxConcurrentPolls);
            await _runner.StartAsync(CancellationToken.None);
            return _runner;
        }

        private static PostBuildQueue Message(string pipelineRunName, string projectKey = "tenant-1") => new()
        {
            ProjectKey = projectKey,
            PipelineRunName = pipelineRunName,
            PipelineType = PipelineTypes.RepoDeployment,
            PipelineEventType = PipelineEventTypes.RetrieveLog
        };

        private static BlocksContext ContextOf(string tenantId) => BlocksContext.Create(
            tenantId, new[] { "role" }, "user-1", true, "uri", "org",
            DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
            "phone", "display", "oauth", tenantId);

        private static async Task Eventually(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting until {what}.");
                await Task.Delay(10);
            }
        }

        [Fact]
        public async Task TryStartAsync_ReturnsAtOnce_AndTheFollowRunsInTheBackground()
        {
            var runner = await StartedRunner();
            var gate = NewGate();

            var started = await runner.TryStartAsync(Message("run-1"), gate.Poll).WaitAsync(Timeout);

            started.Should().BeTrue();
            await gate.Started.WaitAsync(Timeout);
            runner.ActiveCount.Should().Be(1);

            gate.Open();
            await Eventually(() => runner.ActiveCount == 0, "the finished follow is removed");
            _queuedAgain.Should().BeEmpty();
        }

        [Fact]
        public async Task TryStartAsync_SameRunWhileFollowed_IsDropped_AndCanStartAgainOnceItEnds()
        {
            var runner = await StartedRunner();
            var first = NewGate();

            (await runner.TryStartAsync(Message("run-1"), first.Poll)).Should().BeTrue();
            await first.Started.WaitAsync(Timeout);

            var repeated = NewGate();
            (await runner.TryStartAsync(Message("run-1"), repeated.Poll)).Should().BeFalse();
            (await runner.TryStartAsync(Message("run-1", "tenant-2"), NewGate().Poll)).Should().BeTrue("another tenant's run is another follow");
            (await runner.TryStartAsync(Message("run-2"), NewGate().Poll)).Should().BeTrue();

            first.Open();
            await Eventually(() => runner.ActiveCount == 2, "the first follow ends");

            (await runner.TryStartAsync(Message("run-1"), repeated.Poll)).Should().BeTrue();
            await repeated.Started.WaitAsync(Timeout);
            first.Runs.Should().Be(1);
            repeated.Runs.Should().Be(1);
            _queuedAgain.Should().BeEmpty("a dropped repeat is not queued again");
        }

        [Fact]
        public async Task FollowsBeyondTheLimit_WaitForAFreeSlot_WithoutHoldingTheCaller()
        {
            var runner = await StartedRunner(maxConcurrentPolls: 2);
            var first = NewGate();
            var second = NewGate();
            var third = NewGate();

            (await runner.TryStartAsync(Message("run-1"), first.Poll).WaitAsync(Timeout)).Should().BeTrue();
            (await runner.TryStartAsync(Message("run-2"), second.Poll).WaitAsync(Timeout)).Should().BeTrue();
            (await runner.TryStartAsync(Message("run-3"), third.Poll).WaitAsync(Timeout)).Should().BeTrue();

            await Task.WhenAll(first.Started, second.Started).WaitAsync(Timeout);
            await Task.Delay(200);
            third.Started.IsCompleted.Should().BeFalse("two follows already run");
            runner.ActiveCount.Should().Be(3);

            first.Open();
            await third.Started.WaitAsync(Timeout);
        }

        [Fact]
        public async Task FailingFollow_IsLogged_AndFreesItsSlot()
        {
            var runner = await StartedRunner(maxConcurrentPolls: 1);

            (await runner.TryStartAsync(Message("run-1"), _ => throw new InvalidOperationException("boom"))).Should().BeTrue();
            var next = NewGate();
            (await runner.TryStartAsync(Message("run-2"), next.Poll)).Should().BeTrue();

            await next.Started.WaitAsync(Timeout);
            await Eventually(() => runner.ActiveCount == 1, "the failed follow is removed");
            _logger.Verify(
                l => l.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("run-1", StringComparison.Ordinal)),
                    It.IsAny<InvalidOperationException>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
        }

        [Fact]
        public async Task Follow_RunsInItsOwnScope_UnderTheContextTheMessageArrivedWith()
        {
            var runner = await StartedRunner();
            LogRetrievalService? seenService = null;
            string? seenTenant = null;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            BlocksContext.SetContext(ContextOf("tenant-1"));
            await runner.TryStartAsync(Message("run-1"), service =>
            {
                seenService = service;
                seenTenant = BlocksContext.GetContext()?.TenantId;
                done.SetResult();
                return Task.CompletedTask;
            });
            BlocksContext.ClearContext();

            await done.Task.WaitAsync(Timeout);
            seenService.Should().NotBeNull();
            seenTenant.Should().Be("tenant-1");
        }

        [Fact]
        public async Task StopAsync_QueuesEveryUnfinishedFollowAgain_OnceEach_UnderItsContext()
        {
            var runner = await StartedRunner(maxConcurrentPolls: 1);
            var running = NewGate();
            var running1 = Message("run-1");
            var waiting2 = Message("run-2", "tenant-2");

            BlocksContext.SetContext(ContextOf("tenant-1"));
            await runner.TryStartAsync(running1, running.Poll);
            BlocksContext.SetContext(ContextOf("tenant-2"));
            await runner.TryStartAsync(waiting2, NewGate().Poll);
            BlocksContext.ClearContext();
            await running.Started.WaitAsync(Timeout);

            await runner.StopAsync(CancellationToken.None).WaitAsync(Timeout);

            _queuedAgain.Should().HaveCount(2);
            _queuedAgain.Should().Contain(q => q.Message.Payload == running1 && q.TenantId == "tenant-1");
            _queuedAgain.Should().Contain(q => q.Message.Payload == waiting2 && q.TenantId == "tenant-2");
            _queuedAgain.Should().OnlyContain(q =>
                q.Message.ConsumerName == CloudBuildConstants.POST_BUILD_LISTENER && q.Message.ScheduledEnqueueTimeUtc == null);

            // The follow that was running ends later; it was handed back already and is not queued a second time.
            running.Open();
            await Task.Delay(100);
            _queuedAgain.Should().HaveCount(2);
        }

        [Fact]
        public async Task TryStartAsync_AfterStop_QueuesTheMessageAgainForAnotherWorker()
        {
            var runner = await StartedRunner();
            await runner.StopAsync(CancellationToken.None).WaitAsync(Timeout);
            var gate = NewGate();
            var message = Message("run-1");

            BlocksContext.SetContext(ContextOf("tenant-1"));
            var started = await runner.TryStartAsync(message, gate.Poll);

            started.Should().BeFalse();
            var queued = _queuedAgain.Should().ContainSingle().Subject;
            queued.Message.Payload.Should().BeSameAs(message);
            queued.TenantId.Should().Be("tenant-1");
            gate.Runs.Should().Be(0);
        }

        [Fact]
        public void Constructor_RejectsANonPositiveLimit()
        {
            var act = () => new BuildLogPollRunner(
                new Mock<IServiceScopeFactory>().Object, _messageClient.Object, _logger.Object, maxConcurrentPolls: 0);

            act.Should().Throw<ArgumentOutOfRangeException>();
        }

        [Theory]
        [InlineData("10", 10)]
        [InlineData("1", 1)]
        [InlineData("0", BuildLogPollRunner.DefaultMaxConcurrentPolls)]
        [InlineData("-3", BuildLogPollRunner.DefaultMaxConcurrentPolls)]
        [InlineData("many", BuildLogPollRunner.DefaultMaxConcurrentPolls)]
        [InlineData(null, BuildLogPollRunner.DefaultMaxConcurrentPolls)]
        public void ReadMaxConcurrentPolls_UsesAPositiveSettingOrTheDefault(string? value, int expected)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [BuildLogPollRunner.MaxConcurrentPollsKey] = value })
                .Build();

            BuildLogPollRunner.ReadMaxConcurrentPolls(configuration).Should().Be(expected);
        }
    }
}
