using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.AnalyticsTool.Services.Sca;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.RepositoryServices;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Validators;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using XUnitTest.Devops.Deployment;
using XUnitTest.TestDoubles;
using Xunit;
using Xunit.Abstractions;

namespace XUnitTest.Integration
{
    /// <summary>
    /// Spec §5, P1 and P2: timed repo-update saves through <see cref="BuildService.UpdateRepoDomain"/> against the
    /// local MongoDB, with fakes only for the tenant context and the tenant lookup. Skipped unless RELEASE_PERF=1, so
    /// the normal suite stays deterministic:
    /// <c>RELEASE_PERF=1 dotnet test server/XUnitTest/XUnitTest.csproj --filter Category=Performance</c>.
    /// The baseline (8230a66) is the same one-domain scenario on that commit's code.
    /// </summary>
    [Collection(MongoIntegrationCollection.Name)]
    [Trait("Category", "Performance")]
    public class CustomDomainSavePerformanceTests : IDisposable
    {
        private const int Saves = 50;
        private const int Warmup = 5;
        private readonly MongoIntegrationFixture _fixture;
        private readonly ITestOutputHelper _output;
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];

        public CustomDomainSavePerformanceTests(MongoIntegrationFixture fixture, ITestOutputHelper output)
        {
            _fixture = fixture;
            _output = output;
        }

        public void Dispose() => BlocksContext.ClearContext();

        private static bool Enabled => Environment.GetEnvironmentVariable("RELEASE_PERF") == "1";

        private string Host(int i) => $"perf-{_run}-{i}.example.com";

        /// <summary>A BuildService over the real RepoRepository on MongoDB; the project's verified domains are <paramref name="verified"/>.</summary>
        private (BuildService Service, Repo Repo) Arrange(IEnumerable<string> verified)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["RootTenantId"] = "root",
                ["BlockedCustomDeploymentDomain:0"] = "slsblx.com",
                ["BlockedCustomDeploymentDomain:1"] = "seliseblocks.com",
            }).Build();
            var repos = new RepoRepository(_fixture.DbContextProvider, config, NullLogger<RepoRepository>.Instance,
                new Mock<IBlocksSecret>().Object, new PassThroughReleaseDataAccess());
            var repo = new Repo
            {
                ItemId = Guid.NewGuid().ToString("N"),
                ProjectId = Guid.NewGuid().ToString("N"),
                RepoName = "org/perf-" + _run,
                Branch = "main",
                DeploymentType = "Manual"
            };
            repos.SaveRepo(repo).GetAwaiter().GetResult();

            var f = new DeploymentServiceFactory();
            var project = new Tenant { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = repo.ProjectId, Applications = [] };
            foreach (var domain in verified)
                project.Applications.Add(new() { Domain = "https://" + domain, IsDomainVerified = true });
            f.TenantLookup.Setup(t => t.GetProjectAsync(repo.ProjectId)).ReturnsAsync(project);

            var customDomains = new RepoCustomDomainService(new RepoDomainUpdateValidator(config), repos, f.TenantLookup.Object,
                new ListLogger<RepoCustomDomainService>(), f.Notification.Object);
            var service = new BuildService(NullLogger<BuildService>.Instance,
                new BuildAndRepoRepositories(f.BuildRepo.Object, repos), f.Vcs.Object, f.PipelineRunService(), new DeployGates(f.DeploymentModeService()),
                customDomains, new DeploymentFollowUps(f.MessageClient.Object, f.MonitorProvisioning.Object, f.Notification.Object));

            BlocksContext.SetContext(BlocksContext.Create(
                repo.ProjectId, new[] { "role" }, "user-1", true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", repo.ProjectId));
            return (service, repo);
        }

        private async Task<List<double>> TimeAsync(BuildService service, Func<int, RepoWithDomain> entry)
        {
            var timings = new List<double>();
            for (var i = 0; i < Warmup + Saves; i++)
            {
                var stopwatch = Stopwatch.StartNew();
                var result = await service.UpdateRepoDomain(new RepoDomainUpdateRequest { ProjectEnv = "prod", repoWithDomains = [entry(i)] });
                stopwatch.Stop();
                result.IsSuccess.Should().BeTrue(result.Message + " " + string.Join("; ", result.Errors?.Values ?? []));
                if (i >= Warmup)
                    timings.Add(stopwatch.Elapsed.TotalMilliseconds);
            }
            return timings;
        }

        private static double Percentile(List<double> values, double p)
        {
            var sorted = values.OrderBy(v => v).ToList();
            var rank = (int)Math.Ceiling(p / 100 * sorted.Count) - 1;
            return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
        }

        private void Report(string name, List<double> timings) =>
            _output.WriteLine($"{name}: n={timings.Count} p50={Percentile(timings, 50):F2} ms p95={Percentile(timings, 95):F2} ms " +
                              $"min={timings.Min():F2} ms max={timings.Max():F2} ms");

        // P1: 50 sequential one-domain saves through the single field, each a new verified host.
        [Fact]
        public async Task P1_OneDomainSave_SingleField()
        {
            if (!Enabled) { _output.WriteLine("Skipped: set RELEASE_PERF=1 to run the custom-domain timing test."); return; }
            var (service, repo) = Arrange(Enumerable.Range(0, Warmup + Saves).Select(Host));

            var timings = await TimeAsync(service, i => new RepoWithDomain { RepoId = repo.ItemId, RepoUrl = "https://github.com/org/perf", CustomDeploymentDomain = Host(i) });

            Report("P1 one-domain save (single field)", timings);
        }

        // P1: the same as a one-item list.
        [Fact]
        public async Task P1_OneDomainSave_OneItemList()
        {
            if (!Enabled) { _output.WriteLine("Skipped: set RELEASE_PERF=1 to run the custom-domain timing test."); return; }
            var (service, repo) = Arrange(Enumerable.Range(0, Warmup + Saves).Select(Host));

            var timings = await TimeAsync(service, i => new RepoWithDomain { RepoId = repo.ItemId, RepoUrl = "https://github.com/org/perf", CustomDeploymentDomains = [Host(i)] });

            Report("P1 one-domain save (one-item list)", timings);
        }

        // P2: each save sets a list of 10 new verified hosts (and frees the previous 10). Budget: p95 <= 1.5 s.
        [Fact]
        public async Task P2_TenDomainSave()
        {
            if (!Enabled) { _output.WriteLine("Skipped: set RELEASE_PERF=1 to run the custom-domain timing test."); return; }
            var (service, repo) = Arrange(Enumerable.Range(0, (Warmup + Saves) * 10).Select(Host));

            var timings = await TimeAsync(service, i => new RepoWithDomain
            {
                RepoId = repo.ItemId,
                RepoUrl = "https://github.com/org/perf",
                CustomDeploymentDomains = Enumerable.Range(i * 10, 10).Select(Host).ToList()
            });

            Report("P2 ten-domain save", timings);
            Percentile(timings, 95).Should().BeLessThanOrEqualTo(1500, "P2 budget");
        }
    }
}
