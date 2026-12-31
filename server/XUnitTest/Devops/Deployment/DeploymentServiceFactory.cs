using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Entities;
using Blocks.Genesis;
using Blocks.Secrets;
using Devops.DomainService.AnalyticsTool.Services.Sca;
using Devops.DomainService.DataGatewayDeployment.Services;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Shared.Interfaces;
using Devops.DomainService.TestingTools;
using Devops.DomainService.VersionControlSystems.Interfaces;
using Devops.DomainService.Validators;
using FluentValidation;
using Devops.DomainService.Shared.Models;
using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using XUnitTest.TestDoubles;

namespace XUnitTest.Devops.Deployment
{
    /// <summary>
    /// Builds the deployment object graph (BuildService, TestReportService and the
    /// concrete services they depend on) from mocks. Infrastructure concretes
    /// (Kubernetes, message broker) are supplied as mocks and are never exercised by
    /// the tests that use this factory; only the repository/validator/HTTP delegating
    /// paths are asserted.
    /// </summary>
    public sealed class DeploymentServiceFactory
    {
        public Mock<IBuildRepository> BuildRepo { get; } = new();
        public Mock<IRepoRepository> RepoRepo { get; } = new();
        public Mock<IVersionControlService> Vcs { get; } = new();
        public Mock<IGithubWebhookService> Webhook { get; } = new();
        public Mock<IHttpHelperServices> Http { get; } = new();
        public Mock<ICloudBuildSecret> Secret { get; } = new();
        public Mock<ITokenRepository> TokenRepo { get; } = new();
        public Mock<IMessageClient> MessageClient { get; } = new();
        public Mock<IMonitorProvisioningService> MonitorProvisioning { get; } = new();
        public Mock<INotificationService> Notification { get; } = new();
        public Mock<IDataGatewayDeploymentRepository> DataGatewayRepo { get; } = new();
        public Mock<ITenantLookupRepository> TenantLookup { get; } = new();
        public Mock<IDbContextProvider> DbProvider { get; } = new();
        /// <summary>The logger of <see cref="CustomDomainService"/>, so tests can assert what a failed save logged.</summary>
        internal ListLogger<RepoCustomDomainService> CustomDomainLogger { get; } = new();
        public Mock<IValidator<BuildRequest>> BuildValidator { get; } = new();
        public Mock<IServiceScopeFactory> ScopeFactory { get; } = new();
        public Mock<IKubernetes> Kubernetes { get; } = new();
        public Mock<ICustomObjectsOperations> CustomObjects { get; } = new();
        public Mock<ICoreV1Operations> CoreV1 { get; } = new();
        public IConfiguration Config { get; }

        private PipelineRunService _pipelineRunService;

        public DeploymentServiceFactory()
        {
            Config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RootTenantId"] = "root",
                    ["ScaToolsApiBaseUri"] = "https://sca.example.com",
                    // The spec's example blocked list (§7).
                    ["BlockedCustomDeploymentDomain:0"] = "slsblx.com",
                    ["BlockedCustomDeploymentDomain:1"] = "seliseblocks.com"
                })
                .Build();

            Kubernetes.SetupGet(k => k.CustomObjects).Returns(CustomObjects.Object);
            Kubernetes.SetupGet(k => k.CoreV1).Returns(CoreV1.Object);
        }

        /// <summary>
        /// Cached so a test can arrange the Kubernetes mocks and have the same instance reached
        /// through BuildService and LogRetrievalService.
        /// </summary>
        public PipelineRunService PipelineRunService() =>
            _pipelineRunService ??= new(Kubernetes.Object, TokenRepo.Object, Config, Secret.Object);

        public DependencyTrackAnalyticsService ScaAnalyticsService()
        {
            var repoService = new DependencyTrackRepositoryService(DbProvider.Object, new Mock<IKeyValueStore>().Object, new Mock<ILogger<DependencyTrackRepositoryService>>().Object);
            return new DependencyTrackAnalyticsService(
                new Mock<ILogger<DependencyTrackAnalyticsService>>().Object,
                Http.Object, new BuildAndRepoRepositories(BuildRepo.Object, RepoRepo.Object), repoService, Secret.Object, Config, Notification.Object);
        }

        public TestReportService TestReportService() =>
            new(BuildRepo.Object,
                new SASTStrategy(Http.Object, Secret.Object, Config),
                ScaAnalyticsService(),
                new DASTStrategy());

        public LogRetrievalService LogRetrievalService() =>
            new(new BuildAndRepoRepositories(BuildRepo.Object, RepoRepo.Object), PipelineRunService(),
                MessageClient.Object, Notification.Object, DataGatewayRepo.Object);

        /// <summary>The real mode step over the webhook mock, so BuildService tests arrange GitHub outcomes on <see cref="Webhook"/>.</summary>
        public DeploymentModeService DeploymentModeService() =>
            new(new Mock<ILogger<DeploymentModeService>>().Object, RepoRepo.Object, Webhook.Object);

        public BuildService BuildService() =>
            new(new Mock<ILogger<BuildService>>().Object,
                new BuildAndRepoRepositories(BuildRepo.Object, RepoRepo.Object), Vcs.Object,
                PipelineRunService(), new DeployGates(DeploymentModeService(), BillingGuard),
                CustomDomainsOverride ?? CustomDomainService(), new DeploymentFollowUps(MessageClient.Object, MonitorProvisioning.Object, Notification.Object));

        /// <summary>When set, the build and custom-domain services ask it before starting anything (billing); null = no check.</summary>
        public global::Devops.DomainService.Billing.IReleaseBillingGuard BillingGuard { get; set; }

        /// <summary>
        /// The real repo-update service over the mocks: the real request validator over <see cref="Config"/>,
        /// <see cref="RepoRepo"/>, <see cref="TenantLookup"/> and <see cref="Notification"/>.
        /// </summary>
        /// <summary>When set, <see cref="BuildService"/> gets this instead of the real <see cref="CustomDomainService"/>.</summary>
        public IRepoCustomDomainService CustomDomainsOverride { get; set; }

        public RepoCustomDomainService CustomDomainService() =>
            new(new RepoDomainUpdateValidator(Config), RepoRepo.Object, TenantLookup.Object, CustomDomainLogger, Notification.Object, BillingGuard);

        /// <summary>
        /// Arranges a repo-update that passes every check: <paramref name="repo"/> is found in
        /// <paramref name="tenantId"/> and editable, the project's verified domains are <paramref name="verified"/>,
        /// no reservation exists unless <paramref name="rows"/> says so, and every write succeeds (matched 1,
        /// modified 1). Tests override single setups afterwards.
        /// </summary>
        public void ArrangeCustomDomainSave(string tenantId, Repo repo, IEnumerable<string> verified = null, List<RepoCustomDomain> rows = null)
        {
            RepoRepo.Setup(r => r.GetRepo(repo.ItemId, tenantId)).ReturnsAsync(repo);
            RepoRepo.Setup(r => r.CanEditRepoAsync(repo.ItemId)).ReturnsAsync(true);
            var project = new Tenant { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = tenantId, Applications = [] };
            foreach (var domain in verified ?? [])
                project.Applications.Add(new() { Domain = domain, IsDomainVerified = true });
            TenantLookup.Setup(t => t.GetProjectAsync(tenantId)).ReturnsAsync(project);
            RepoRepo.Setup(r => r.FindRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
                .ReturnsAsync(() => rows ?? []);
            RepoRepo.Setup(r => r.CheckRepoCustomDomainAsync(It.IsAny<string>())).Returns(Task.CompletedTask);
            RepoRepo.Setup(r => r.InsertRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<RepoCustomDomain>>())).Returns(Task.CompletedTask);
            RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .ReturnsAsync(new BulkOperationSummary { RequestedCount = 1, MatchedCount = 1, ModifiedCount = 1, IsAcknowledged = true });
            RepoRepo.Setup(r => r.DeleteRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<string>>())).Returns(Task.CompletedTask);
        }

        public Mock<ISecretService> SecretService { get; } = new();

        public DeploymentTeardownService DeploymentTeardownService() =>
            new(new Mock<ILogger<DeploymentTeardownService>>().Object,
                TenantLookup.Object, RepoRepo.Object, BuildService(), SecretService.Object, Notification.Object);
    }
}
