using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Api.Billing;
using BillingDriver;
using Devops.DomainService.Billing;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace XUnitTest.Api
{
    /// <summary>The Api's driver-backed billing guard: allowed, denied, and every way billing fails open.</summary>
    public class BillingGuardClientTests
    {
        private readonly Mock<IBillingGuard> _guard = new();
        private readonly Mock<IBillingDriverService> _driver = new();
        private GuardCheck _sent;
        private BillingCallContext _context;

        public BillingGuardClientTests() => _driver.SetupGet(d => d.Guard).Returns(_guard.Object);

        private BillingGuardClient Client(bool registerDriver = true, TimeSpan? timeout = null)
        {
            var services = new ServiceCollection();
            if (registerDriver) services.AddScoped(_ => _driver.Object);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["Billing:Workspace"] = "live" })
                .Build();
            return new BillingGuardClient(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), configuration,
                NullLogger<BillingGuardClient>.Instance)
            { Timeout = timeout ?? BillingGuardClient.DefaultTimeout };
        }

        private void Answer(BillingDriverResponse<GuardDecision> response) =>
            _guard.Setup(g => g.CheckAsync(It.IsAny<BillingCallContext>(), It.IsAny<GuardCheck>(), It.IsAny<CancellationToken>()))
                .Callback<BillingCallContext, GuardCheck, CancellationToken>((c, r, _) => { _context = c; _sent = r; })
                .ReturnsAsync(response);

        private static BillingDriverResponse<GuardDecision> Decision(GuardDecision decision) =>
            new() { IsSuccess = true, StatusCode = HttpStatusCode.OK, Data = decision };

        [Fact]
        public async Task Allowed_Proceeds_AndSendsTheProjectSubjectAndScope()
        {
            Answer(Decision(new GuardDecision(true, GuardDecisionReasons.NoRule, BillingOperations.BuildStart, "ok")));

            var outcome = await Client().CheckAsync("GROUP-1", BillingOperations.BuildStart, 1, null, "PTENANT-1");

            outcome.Allowed.Should().BeTrue();
            outcome.Refusal.Should().BeNull();
            _sent.Should().Be(new GuardCheck("ext:group-1", BillingOperations.BuildStart, 1, null, "ptenant-1"));
            _context.Workspace.Should().Be("live");
            _context.Actor.Should().Be(BillingGuardClient.Actor);
        }

        [Fact]
        public async Task Denied_ReturnsTheRefusalWithBillingsFields()
        {
            Answer(Decision(new GuardDecision(false, GuardDecisionReasons.PlanLimit, BillingOperations.Deploy, "Your plan allows 10 deploys.",
                Feature: "deploys", Limit: 10, Used: 10, Requested: 1, Plan: "free", UpgradeHint: "starter")));

            var outcome = await Client().CheckAsync("group-1", BillingOperations.Deploy);

            outcome.IsDenied.Should().BeTrue();
            outcome.Refusal.Should().BeEquivalentTo(new BillingRefusal
            {
                Reason = "plan_limit", Operation = BillingOperations.Deploy, Feature = "deploys", Limit = 10, Used = 10, Requested = 1,
                Plan = "free", UpgradeHint = "starter", Message = "Your plan allows 10 deploys."
            });
            outcome.Refusal.Code.Should().Be("billing_denied");
        }

        [Fact]
        public async Task AnErrorAnswer_Proceeds()
        {
            Answer(new BillingDriverResponse<GuardDecision> { IsSuccess = false, StatusCode = HttpStatusCode.ServiceUnavailable, Error = "unavailable" });

            (await Client().CheckAsync("group-1", BillingOperations.BuildStart)).Allowed.Should().BeTrue();
        }

        [Fact]
        public async Task AnException_Proceeds()
        {
            _guard.Setup(g => g.CheckAsync(It.IsAny<BillingCallContext>(), It.IsAny<GuardCheck>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("mongo down"));

            (await Client().CheckAsync("group-1", BillingOperations.BuildStart)).Allowed.Should().BeTrue();
        }

        [Fact]
        public async Task BillingNotRegistered_Proceeds()
        {
            (await Client(registerDriver: false).CheckAsync("group-1", BillingOperations.BuildStart)).Allowed.Should().BeTrue();
            _guard.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task NoAnswerInTime_Proceeds()
        {
            // A driver that ignores the token and never answers: the timeout still lets the build go on.
            _guard.Setup(g => g.CheckAsync(It.IsAny<BillingCallContext>(), It.IsAny<GuardCheck>(), It.IsAny<CancellationToken>()))
                .Returns(new TaskCompletionSource<BillingDriverResponse<GuardDecision>>().Task);

            var started = DateTime.UtcNow;
            var outcome = await Client(timeout: TimeSpan.FromMilliseconds(100)).CheckAsync("group-1", BillingOperations.BuildStart);

            outcome.Allowed.Should().BeTrue();
            (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task NoOpClient_AlwaysProceeds()
        {
            var client = new NoOpBillingGuardClient();
            client.IsConfigured.Should().BeFalse();
            (await client.CheckAsync("group-1", BillingOperations.Deploy)).Allowed.Should().BeTrue();
        }

        [Theory]
        [InlineData("true", true)]
        [InlineData("True", true)]
        [InlineData("false", false)]
        [InlineData("", false)]
        [InlineData("a-tenant-id", false)]
        [InlineData(null, false)]
        public void Billing_is_on_only_when_the_switch_is_true(string value, bool on) =>
            ApiBillingRegistration.IsConfigured(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["Billing:Enabled"] = value }).Build()).Should().Be(on);
    }
}
