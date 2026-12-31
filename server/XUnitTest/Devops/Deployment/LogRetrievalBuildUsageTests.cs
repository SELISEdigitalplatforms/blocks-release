using Devops.DomainService.AnalyticsTool.Services.Sca;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.TestDoubles;
using Xunit;

namespace XUnitTest.Devops.Deployment
{
    /// <summary>
    /// UpdateDeploymentStatus hands a decided build (Succeeded or Failed) to <see cref="IBuildUsageReporter"/> once, with the
    /// stored build, its tenant and the poller's clock; anything else is not reported, and a reporter failure never fails the
    /// status update.
    /// </summary>
    public class LogRetrievalBuildUsageTests
    {
        private const string Tenant = "tenant-1";
        private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

        private readonly DeploymentServiceFactory _f = new();
        private readonly Mock<IBuildUsageReporter> _reporter = new();
        private readonly ListLogger<LogRetrievalService> _logger = new();
        private readonly Build _build = new() { ItemId = "b1", RepoId = "r1", CreatedBy = "starter", Events = new() };

        public LogRetrievalBuildUsageTests()
        {
            _f.BuildRepo.Setup(b => b.GetBuildByPipelineRunName("run-1", Tenant)).ReturnsAsync(_build);
            _f.RepoRepo.Setup(r => r.GetRepo("r1", Tenant)).ReturnsAsync(new Repo { ItemId = "r1" });
            _f.RepoRepo.Setup(r => r.UpdateRepo(It.IsAny<RepoUpdateRequest>(), Tenant)).ReturnsAsync(true);
            _reporter.Setup(r => r.BuildFinishedAsync(It.IsAny<Build>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        }

        private LogRetrievalService Service() =>
            new(new BuildAndRepoRepositories(_f.BuildRepo.Object, _f.RepoRepo.Object), _f.PipelineRunService(), _f.MessageClient.Object, _f.Notification.Object,
                _f.DataGatewayRepo.Object, _logger, _reporter.Object)
            { Time = new FakeTimeProvider(Now) };

        [Theory]
        [InlineData("Succeeded")]
        [InlineData("Failed")]
        public async Task ADecidedBuild_IsReportedOnce(string outcome)
        {
            await Service().UpdateDeploymentStatus("run-1", Tenant, outcome);

            _reporter.Verify(r => r.BuildFinishedAsync(_build, Tenant, outcome, Now, It.IsAny<CancellationToken>()), Times.Once);
            _reporter.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("Running")]
        [InlineData("Pending")]
        [InlineData("")]
        public async Task AnUndecidedOutcome_IsNotReported(string outcome)
        {
            await Service().UpdateDeploymentStatus("run-1", Tenant, outcome);
            _reporter.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task NoBuild_IsNotReported()
        {
            _f.BuildRepo.Setup(b => b.GetBuildByPipelineRunName("run-1", Tenant)).ReturnsAsync((Build)null!);
            await Service().UpdateDeploymentStatus("run-1", Tenant, "Succeeded");
            _reporter.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task TheReporterThrows_TheStatusIsStillStoredAndTheFailureLogged()
        {
            _reporter.Setup(r => r.BuildFinishedAsync(It.IsAny<Build>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("billing down"));

            var act = () => Service().UpdateDeploymentStatus("run-1", Tenant, "Succeeded");

            await act.Should().NotThrowAsync();
            _f.BuildRepo.Verify(b => b.UpdateBuildEvents("run-1", It.IsAny<List<BuildEventResponse>>(), It.IsAny<string>(), "Succeeded", Tenant), Times.Once);
            _f.RepoRepo.Verify(r => r.UpdateRepo(It.Is<RepoUpdateRequest>(u => u.LastDeploymentStatus == "Succeeded"), Tenant), Times.Once);
            _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
        }
    }
}
