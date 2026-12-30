using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Billing.Core.Usage;
using BillingDriver;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Release;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Worker.BuildUsage;
using XUnitTest.TestDoubles;
using Xunit;
using DriverUsageEvent = BillingDriver.UsageEventInput;

namespace XUnitTest.Worker
{
    /// <summary>
    /// The Worker's build-usage reporter over a stubbed billing driver: one build.finished event per build (id = build id,
    /// subject ext:&lt;tenantGroupId&gt;, scope = tenant, minutes rounded up), the workspace from configuration, and every
    /// billing problem logged, never thrown.
    /// </summary>
    public class BillingBuildUsageReporterTests
    {
        private const string Tenant = "0A1B2C3D4E5F60718293A4B5C6D7E8F9";
        private const string Group = "G-ROUP1";
        private static readonly DateTimeOffset Started = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset Finished = Started.AddMinutes(12).AddSeconds(5);

        private readonly Mock<IBillingUsage> _usage = new();
        private readonly Mock<IBillingDriverService> _billing = new();
        private readonly Mock<ITenants> _tenants = new();
        private readonly ListLogger<BillingBuildUsageReporter> _logger = new();
        private readonly List<(BillingCallContext Context, UsageIngestRequest Request)> _calls = new();
        private Dictionary<string, string?> _settings = new() { ["Billing:Workspace"] = "live" };

        public BillingBuildUsageReporterTests()
        {
            _billing.SetupGet(b => b.Usage).Returns(_usage.Object);
            _tenants.Setup(t => t.GetTenantByID(Tenant)).Returns(new Tenant { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = Tenant, TenantGroupId = Group });
            Answer(Accepted());
        }

        private void Answer(BillingDriverResponse<IngestResult> response) =>
            _usage.Setup(u => u.IngestAsync(It.IsAny<BillingCallContext>(), It.IsAny<UsageIngestRequest>(), It.IsAny<CancellationToken>()))
                .Callback<BillingCallContext, UsageIngestRequest, CancellationToken>((c, r, _) => _calls.Add((c, r)))
                .ReturnsAsync(response);

        private static BillingDriverResponse<IngestResult> Accepted(IngestStatus status = IngestStatus.Accepted) => new()
        {
            IsSuccess = true,
            StatusCode = HttpStatusCode.OK,
            Data = new IngestResult(status == IngestStatus.Accepted ? 1 : 0, status == IngestStatus.Duplicate ? 1 : 0,
                status == IngestStatus.Unattributed ? 1 : 0, status == IngestStatus.Rejected ? 1 : 0,
                [new IngestEventResult(0, "b1", status, status == IngestStatus.Rejected ? "usage_invalid" : null, null, null)]),
        };

        private BillingBuildUsageReporter Reporter() =>
            new(_billing.Object, _tenants.Object, new ConfigurationBuilder().AddInMemoryCollection(_settings).Build(), _logger);

        private static Build FinishedBuild() => new() { ItemId = "b1", RepoId = "r1", CreatedDate = Started.UtcDateTime, Events = new() };

        private IEnumerable<(BillingCallContext Context, UsageIngestRequest Request)> Sent(string code) => _calls.Where(c => c.Request.Events!.Single()!.Code == code);

        private DriverUsageEvent SentEvent(string code = "build.finished") => Sent(code).Single().Request.Events!.Single()!;

        [Fact]
        public async Task SendsOneBuildFinishedEvent_WithTheMeterShape()
        {
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);

            var (context, request) = Sent("build.finished").Single();
            context.Workspace.Should().Be("live");
            context.IdempotencyKey.Should().BeNull("the event id makes a retry a duplicate; a key would refuse a retry with other minutes");
            context.Actor.Should().Be("system:blocks-release");
            request.AllowPartial.Should().BeFalse();
            request.Backfill.Should().BeFalse();

            var e = SentEvent();
            e.EventId.Should().Be("b1");
            e.Code.Should().Be("build.finished");
            e.Subject.Should().Be("ext:g-roup1");
            e.Scope.Should().Be(Tenant.ToLowerInvariant());
            e.Timestamp.Should().Be(Finished);
            e.Source.Should().Be("blocks-release");
            e.Properties!["minutes"].GetDecimal().Should().Be(13m, "12 min 5 s rounds up to 13 whole minutes");
            e.Properties["outcome"].GetString().Should().Be("succeeded");
        }

        [Fact]
        public async Task AFailedBuild_IsReportedToo()
        {
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Failed", Finished);
            SentEvent().Properties!["outcome"].GetString().Should().Be("failed");
            Sent("release.deployed").Should().BeEmpty("a failed build deployed nothing");
        }

        [Fact]
        public async Task ASucceededBuild_IsOneDeployment()
        {
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);

            var e = SentEvent("release.deployed");
            e.EventId.Should().Be("b1-deployed");
            e.Subject.Should().Be("ext:g-roup1");
            e.Scope.Should().Be(Tenant.ToLowerInvariant());
            e.Timestamp.Should().Be(Finished);
        }

        [Fact]
        public async Task TheSameBuildTwice_SendsTheSameEventId()
        {
            var reporter = Reporter();
            await reporter.BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);
            await reporter.BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished.AddMinutes(1));

            _calls.Select(c => c.Request.Events!.Single()!.EventId).Should().Equal("b1-deployed", "b1", "b1-deployed", "b1");
            _calls.Should().OnlyContain(c => c.Context.IdempotencyKey == null);
        }

        [Fact]
        public async Task ADuplicate_IsNotAWarning()
        {
            Answer(Accepted(IngestStatus.Duplicate));
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);
            _logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task TheTenantGroup_IsResolvedFromTheTenant()
        {
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);
            _tenants.Verify(t => t.GetTenantByID(Tenant), Times.Once);
            SentEvent().Subject.Should().Be("ext:g-roup1");
        }

        [Fact]
        public async Task NoTenantGroup_SendsTheScopeOnly()
        {
            _tenants.Setup(t => t.GetTenantByID(Tenant)).Returns((Tenant?)null);
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);

            SentEvent().Subject.Should().BeNull();
            SentEvent().Scope.Should().Be(Tenant.ToLowerInvariant());
        }

        [Fact]
        public async Task TenantLookupThrows_SendsTheScopeOnly()
        {
            _tenants.Setup(t => t.GetTenantByID(Tenant)).Throws(new InvalidOperationException("cache"));
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);
            SentEvent().Subject.Should().BeNull();
        }

        [Fact]
        public async Task NoWorkspaceSetting_UsesLive()
        {
            _settings = new();
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);
            _calls.Should().OnlyContain(c => c.Context.Workspace == "live");
        }

        [Fact]
        public async Task TheDriverThrows_IsLoggedNotThrown()
        {
            _usage.Setup(u => u.IngestAsync(It.IsAny<BillingCallContext>(), It.IsAny<UsageIngestRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("mongo"));

            var act = () => Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);

            await act.Should().NotThrowAsync();
            _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Exception is TimeoutException);
        }

        [Fact]
        public async Task ARefusal_IsLoggedNotThrown()
        {
            Answer(new BillingDriverResponse<IngestResult>
            {
                IsSuccess = false, StatusCode = HttpStatusCode.BadRequest, Error = "usage_invalid", Message = "1 problem(s) in the usage events.",
            });

            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);

            _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("usage_invalid"));
        }

        [Theory]
        [InlineData(IngestStatus.Rejected)]
        [InlineData(IngestStatus.Unattributed)]
        public async Task ARejectedOrUnattributedEvent_IsAWarning(IngestStatus status)
        {
            Answer(Accepted(status));
            await Reporter().BuildFinishedAsync(FinishedBuild(), Tenant, "Succeeded", Finished);
            _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(status.ToString()));
        }

        [Fact]
        public async Task ABuildWithoutAStartTime_IsNotReported()
        {
            await Reporter().BuildFinishedAsync(new Build { ItemId = "b1", Events = new() }, Tenant, "Succeeded", Finished);
            Sent("build.finished").Should().BeEmpty();
            _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
        }

        [Fact]
        public void NoCreatedDate_StartsAtTheEarliestEvent()
        {
            var build = new Build
            {
                ItemId = "b1",
                Events = new()
                {
                    new BuildEventResponse { CreatedAt = Started.AddMinutes(2).UtcDateTime },
                    new BuildEventResponse { CreatedAt = Started.UtcDateTime },
                },
            };
            BillingBuildUsageReporter.StartedAt(build).Should().Be(Started);
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(1, 1)]
        [InlineData(60, 1)]
        [InlineData(61, 2)]
        [InlineData(-30, 0)]
        public void Minutes_RoundUpAndNeverNegative(int seconds, int expected) =>
            BillingBuildUsageReporter.Minutes(Started, Started.AddSeconds(seconds)).Should().Be(expected);
    }
}
