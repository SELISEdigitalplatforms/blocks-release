using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Api.Controllers;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Billing;
using Devops.DomainService.DataGatewayDeployment.Services;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace XUnitTest.Devops.Deployment
{
    /// <summary>
    /// Billing before a build (release.build.start, release.deploy) and before custom domains (release.custom-domain.add): a
    /// denial answers 403 with the billing object and starts, saves or changes nothing; an allowed check lets the work run.
    /// </summary>
    public class BuildBillingGuardTests : IDisposable
    {
        private readonly DeploymentServiceFactory _f = new();
        private readonly Mock<IReleaseBillingGuard> _billing = new();

        private static readonly BillingRefusal Refusal = new()
        {
            Reason = "plan_limit", Operation = BillingOperations.Deploy, Feature = "deploys", Limit = 5, Used = 5, Requested = 1,
            Plan = "free", UpgradeHint = "starter", Message = "Your plan allows 5 deploys a month."
        };

        public BuildBillingGuardTests()
        {
            _f.BillingGuard = _billing.Object;
            _billing.Setup(b => b.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Proceed);
        }

        public void Dispose() => BlocksContext.ClearContext();

        private static void SetContext(string tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId, new[] { "role" }, "user-1", true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", tenantId));

        private Repo ArrangeRepo(string mode = "Manual")
        {
            SetContext("tenant-1");
            var repo = new Repo
            {
                ItemId = "repo-1", ProjectId = "tenant-1", ProjectName = "p", RepoName = "org/web",
                RepoUrl = "https://github.com/org/web.git", Branch = "dev", CreatedBy = "user-1",
                DefaultDeploymentUrl = "web.example.com", DeploymentType = mode,
            };
            _f.RepoRepo.Setup(r => r.GetRepo("repo-1")).ReturnsAsync(repo);
            _f.RepoRepo.Setup(r => r.GetRepoByBranch("tenant-1", "org/web", "dev")).ReturnsAsync(repo);
            _f.Vcs.Setup(v => v.GetRepoBranchByName("org/web", "dev")).ReturnsAsync((true, string.Empty));
            return repo;
        }

        private void Deny(string operation) =>
            _billing.Setup(b => b.CheckAsync("tenant-1", operation, It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Deny(Refusal));

        private void VerifyNothingStarted()
        {
            _f.TokenRepo.Verify(t => t.getToken(It.IsAny<string>()), Times.Never);
            _f.BuildRepo.Verify(b => b.SaveBuild(It.IsAny<Build>(), It.IsAny<string>()), Times.Never);
            _f.BuildRepo.Verify(b => b.SaveBuild(It.IsAny<Build>()), Times.Never);
            _f.RepoRepo.Verify(r => r.UpdateRepo(It.IsAny<Repo>(), It.IsAny<string>()), Times.Never);
            _f.RepoRepo.Verify(r => r.UpdateRepo(It.IsAny<RepoUpdateRequest>(), It.IsAny<string>()), Times.Never);
            _f.Webhook.Verify(w => w.SetActiveAsync(It.IsAny<Repo>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        private static void ShouldBeTheBillingRefusal(BuildResponse result)
        {
            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            result.Message.Should().Be(Refusal.Message);
            result.Errors.Should().ContainKey("billing").WhoseValue.Should().Be(Refusal.Message);
            result.Billing.Should().BeSameAs(Refusal);
            result.buildId.Should().BeNull();
        }

        [Theory]
        [InlineData(BillingOperations.BuildStart, true)]
        [InlineData(BillingOperations.Deploy, true)]
        [InlineData(BillingOperations.BuildStart, false)]
        [InlineData(BillingOperations.Deploy, false)]
        public async Task ADeniedBuild_StartsNothing(string deniedOperation, bool throughRunBuild)
        {
            ArrangeRepo("Auto");
            Deny(deniedOperation);

            var result = throughRunBuild
                ? await _f.BuildService().RunBuild(new RepoBuildRequest { RepoId = "repo-1", DeploymentType = "auto", viewInBlocksMonitor = true })
                : await _f.BuildService().ManualBuild(new RepoBuildRequest { RepoId = "repo-1", DeploymentType = "auto" });

            ShouldBeTheBillingRefusal(result);
            VerifyNothingStarted();
            _f.MonitorProvisioning.Verify(m => m.CreateMonitorForRepoAsync(It.IsAny<Repo>()), Times.Never);
        }

        [Fact]
        public async Task APushTriggeredBuild_IsRefusedToo_AndSaysSo()
        {
            ArrangeRepo("Auto");
            Deny(BillingOperations.BuildStart);
            var push = """{"ref":"refs/heads/dev","repository":{"full_name":"org/web"},"pusher":{"name":"octo"},"commits":[]}""";

            var result = await _f.BuildService().HandleWebhookEventAsync("push", push, "tenant-1");

            ShouldBeTheBillingRefusal(result);
            VerifyNothingStarted();
        }

        [Fact]
        public async Task AnAllowedBuild_AsksForBothOperations_AndGoesOn()
        {
            ArrangeRepo();

            await _f.BuildService().RunBuild(new RepoBuildRequest { RepoId = "repo-1" });

            _billing.Verify(b => b.CheckAsync("tenant-1", BillingOperations.BuildStart, 1, null, It.IsAny<CancellationToken>()), Times.Once);
            _billing.Verify(b => b.CheckAsync("tenant-1", BillingOperations.Deploy, 1, null, It.IsAny<CancellationToken>()), Times.Once);
            // Past billing, the pipeline is attempted (it reads the owner's token first).
            _f.TokenRepo.Verify(t => t.getToken("user-1"), Times.Once);
        }

        [Fact]
        public async Task NewCustomDomains_Denied_WriteNothing()
        {
            SetContext("tenant-1");
            _f.ArrangeCustomDomainSave("tenant-1", new Repo { ItemId = "r1", ProjectId = "tenant-1" }, ["https://d.com", "https://e.com"]);
            _f.RepoRepo.Setup(r => r.CountRepoCustomDomainsAsync("tenant-1")).ReturnsAsync(3);
            Deny(BillingOperations.CustomDomainAdd);

            var result = await _f.BuildService().UpdateRepoDomain(new RepoDomainUpdateRequest
            {
                ProjectEnv = "prod",
                repoWithDomains = new List<RepoWithDomain> { new() { RepoId = "r1", CustomDeploymentDomains = ["d.com", "e.com"] } }
            });

            ShouldBeTheBillingRefusal((BuildResponse)result);
            _billing.Verify(b => b.CheckAsync("tenant-1", BillingOperations.CustomDomainAdd, 2, 3, It.IsAny<CancellationToken>()), Times.Once);
            _f.RepoRepo.Verify(r => r.InsertRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<RepoCustomDomain>>()), Times.Never);
            _f.RepoRepo.Verify(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
        }

        [Fact]
        public async Task NoNewCustomDomain_DoesNotAskBilling()
        {
            SetContext("tenant-1");
            var repo = new Repo { ItemId = "r1", ProjectId = "tenant-1", CustomDeploymentUrls = ["https://d.com"] };
            _f.ArrangeCustomDomainSave("tenant-1", repo, ["https://d.com"]);

            var result = await _f.BuildService().UpdateRepoDomain(new RepoDomainUpdateRequest
            {
                ProjectEnv = "prod",
                repoWithDomains = new List<RepoWithDomain> { new() { RepoId = "r1", CustomDeploymentDomains = ["d.com"] } }
            });

            result.StatusCode.Should().Be(HttpStatusCode.OK);
            _billing.Verify(b => b.CheckAsync(It.IsAny<string>(), BillingOperations.CustomDomainAdd, It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheController_AnswersADenialWith403(bool runBuild)
        {
            ArrangeRepo();
            Deny(BillingOperations.BuildStart);
            var controller = new BuildController(_f.BuildService(), _f.BuildRepo.Object, _f.RepoRepo.Object, _f.TestReportService(),
                new Mock<IDataGatewayDeploymentService>().Object);

            IActionResult answer = runBuild
                ? await controller.RunBuild(new RepoBuildRequest { RepoId = "repo-1" })
                : (await controller.ManualBuild(new RepoBuildRequest { RepoId = "repo-1" })).Result;

            var objectResult = answer.Should().BeAssignableTo<ObjectResult>().Subject;
            objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            ((BuildResponse)objectResult.Value).Billing.Should().BeSameAs(Refusal);
        }

        [Fact]
        public async Task TheController_AnswersACustomDomainDenialWith403()
        {
            SetContext("tenant-1");
            _f.ArrangeCustomDomainSave("tenant-1", new Repo { ItemId = "r1", ProjectId = "tenant-1" }, ["https://d.com"]);
            Deny(BillingOperations.CustomDomainAdd);
            var controller = new BuildController(_f.BuildService(), _f.BuildRepo.Object, _f.RepoRepo.Object, _f.TestReportService(),
                new Mock<IDataGatewayDeploymentService>().Object)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

            var result = await controller.RepoDomainUpdateRequest(new RepoDomainUpdateRequest
            {
                ProjectEnv = "prod",
                repoWithDomains = new List<RepoWithDomain> { new() { RepoId = "r1", CustomDeploymentDomains = ["d.com"] } }
            });

            result.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            controller.HttpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        }
    }

    /// <summary>The tenant to project mapping and the fail-open rules of Release's billing guard.</summary>
    public class ReleaseBillingGuardTests
    {
        private readonly Mock<IBillingGuardClient> _client = new();
        private readonly Mock<ITenants> _tenants = new();

        public ReleaseBillingGuardTests()
        {
            _client.SetupGet(c => c.IsConfigured).Returns(true);
            _client.Setup(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Proceed);
        }

        private ReleaseBillingGuard Guard() => new(_client.Object, _tenants.Object, NullLogger<ReleaseBillingGuard>.Instance);

        private static Tenant Tenant(string id, string group, bool root = false) =>
            new() { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = id, TenantGroupId = group, IsRootTenant = root };

        [Fact]
        public async Task AsksForTheTenantsProject_WithTheEnvironmentAsScope()
        {
            _tenants.Setup(t => t.GetTenantByID("PT1")).Returns(Tenant("PT1", "GROUP-1"));

            (await Guard().CheckAsync("PT1", BillingOperations.Deploy)).Allowed.Should().BeTrue();

            _client.Verify(c => c.CheckAsync("GROUP-1", BillingOperations.Deploy, 1, null, "PT1", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task PassesTheDenialOn()
        {
            _tenants.Setup(t => t.GetTenantByID("PT1")).Returns(Tenant("PT1", "group-1"));
            var refusal = new BillingRefusal { Reason = "no_subscription" };
            _client.Setup(c => c.CheckAsync("group-1", BillingOperations.BuildStart, 1, null, "PT1", It.IsAny<CancellationToken>()))
                .ReturnsAsync(GuardOutcome.Deny(refusal));

            (await Guard().CheckAsync("PT1", BillingOperations.BuildStart)).Refusal.Should().BeSameAs(refusal);
        }

        [Fact]
        public async Task NotConfigured_ProceedsWithoutAskingOrLookingUp()
        {
            _client.SetupGet(c => c.IsConfigured).Returns(false);

            (await Guard().CheckAsync("PT1", BillingOperations.BuildStart)).Allowed.Should().BeTrue();

            _tenants.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("root")]
        [InlineData("unknown")]
        [InlineData("no-group")]
        [InlineData("throws")]
        [InlineData("")]
        public async Task WhatItCannotBill_Proceeds(string tenantId)
        {
            _tenants.Setup(t => t.GetTenantByID("root")).Returns(Tenant("root", "root-group", root: true));
            _tenants.Setup(t => t.GetTenantByID("unknown")).Returns((Tenant)null);
            _tenants.Setup(t => t.GetTenantByID("no-group")).Returns(Tenant("no-group", null));
            _tenants.Setup(t => t.GetTenantByID("throws")).Throws(new InvalidOperationException("db"));

            (await Guard().CheckAsync(tenantId, BillingOperations.BuildStart)).Allowed.Should().BeTrue();

            _client.Verify(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<decimal?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
