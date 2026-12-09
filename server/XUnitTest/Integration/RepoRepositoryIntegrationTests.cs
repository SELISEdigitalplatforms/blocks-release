using Blocks.Genesis.Entities.Release;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.RepositoryServices;
using Devops.DomainService.Shared.Entities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Devops.DomainService.Shared.Models;
using Moq;
using Xunit;

namespace XUnitTest.Integration
{
    [Collection(MongoIntegrationCollection.Name)]
    public class RepoRepositoryIntegrationTests
    {
        private readonly MongoIntegrationFixture _fixture;
        private readonly IConfiguration _config;

        public RepoRepositoryIntegrationTests(MongoIntegrationFixture fixture)
        {
            _fixture = fixture;
            _config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["RootTenantId"] = "root" })
                .Build();
        }

        private RepoRepository CreateRepo() =>
            new(_fixture.DbContextProvider, _config, new Mock<ILogger<RepoRepository>>().Object, new Mock<IBlocksSecret>().Object, new XUnitTest.TestDoubles.PassThroughReleaseDataAccess());

        private static Repo NewRepo(string projectId = null, string userId = null) => new()
        {
            ItemId = Guid.NewGuid().ToString("N"),
            ProjectId = projectId ?? Guid.NewGuid().ToString("N"),
            BlocksUserId = userId ?? Guid.NewGuid().ToString("N"),
            RepoName = "org/" + Guid.NewGuid().ToString("N"),
            Branch = "main",
            DeploymentType = "Manual"
        };

        [Fact]
        public async Task SaveRepo_ThenGetRepo_RoundTrips()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            var fetched = await sut.GetRepo(repo.ItemId);
            fetched.Should().NotBeNull();
            fetched.RepoName.Should().Be(repo.RepoName);
        }

        [Fact]
        public async Task SaveRepo_Duplicate_DoesNotInsertTwice()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);
            var second = NewRepo(repo.ProjectId);
            second.RepoName = repo.RepoName; // same project + name -> considered existing
            await sut.SaveRepo(second);

            var all = await sut.GetRepos();
            all.Count(r => r.ProjectId == repo.ProjectId && r.RepoName == repo.RepoName).Should().Be(1);
        }

        [Fact]
        public async Task GetRepoWithTenant_ReturnsRepo()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);
            (await sut.GetRepo(repo.ItemId, "any-tenant")).Should().NotBeNull();
        }

        [Fact]
        public async Task GetRepoByBranch_MatchesNameAndBranch()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);
            var found = await sut.GetRepoByBranch("tenant", repo.RepoName, "main");
            found.Should().NotBeNull();
            (await sut.GetRepoByBranch("tenant", repo.RepoName, "nope")).Should().BeNull();
        }

        [Fact]
        public async Task GetRepoBuildList_ReturnsBuildsForRepo()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            await builds.InsertOneAsync(new Build { ItemId = Guid.NewGuid().ToString("N"), RepoId = repoId, RepoName = "org/r" });

            var result = await CreateRepo().GetRepoBuildList(repoId, null, 1, 30);
            result.Should().HaveCount(1);
        }

        private static Build NewBuild(string repoId, string branch, DateTime createdDate,
                                      string itemId = null) => new()
        {
            ItemId = itemId ?? Guid.NewGuid().ToString("N"),
            RepoId = repoId,
            RepoName = "org/r",
            Branch = branch,
            CreatedDate = createdDate
        };

        // H1: only the requested repo's builds come back. The unrelated repo deliberately
        // shares the requested BRANCH - without that, an implementation filtering only by
        // branch would pass this test.
        [Fact]
        public async Task GetRepoBuildList_ReturnsOnlyTheRequestedRepo_EvenWhenAnotherRepoSharesTheBranch()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var otherRepoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var now = DateTime.UtcNow;

            await builds.InsertManyAsync(new[]
            {
                NewBuild(repoId, "main", now.AddMinutes(-1), "mine-1"),
                NewBuild(repoId, "main", now.AddMinutes(-2), "mine-2"),
                NewBuild(otherRepoId, "main", now, "theirs-newest")
            });

            var result = await CreateRepo().GetRepoBuildList(repoId, "main", 1, 30);

            result.Select(b => b.ItemId).Should().BeEquivalentTo(new[] { "mine-1", "mine-2" });
        }

        // H1b: an omitted branch means NO branch filtering. Without this, "filters by
        // branch when asked" and "always filters by branch" are indistinguishable.
        [Fact]
        public async Task GetRepoBuildList_WithoutABranch_ReturnsEveryBranch()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var now = DateTime.UtcNow;

            await builds.InsertManyAsync(new[]
            {
                NewBuild(repoId, "main", now.AddMinutes(-1), "on-main"),
                NewBuild(repoId, "develop", now.AddMinutes(-2), "on-develop")
            });

            var all = await CreateRepo().GetRepoBuildList(repoId, null, 1, 30);
            all.Select(b => b.ItemId).Should().BeEquivalentTo(new[] { "on-main", "on-develop" });

            var onlyMain = await CreateRepo().GetRepoBuildList(repoId, "main", 1, 30);
            onlyMain.Select(b => b.ItemId).Should().BeEquivalentTo(new[] { "on-main" });
        }

        // H1: newest first, and paging walks backwards through time.
        [Fact]
        public async Task GetRepoBuildList_SortsNewestFirstAndPagesThroughTheHistory()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var now = DateTime.UtcNow;

            // Inserted oldest-first so natural order is the opposite of the expected order.
            await builds.InsertManyAsync(new[]
            {
                NewBuild(repoId, "main", now.AddMinutes(-5), "b5"),
                NewBuild(repoId, "main", now.AddMinutes(-4), "b4"),
                NewBuild(repoId, "main", now.AddMinutes(-3), "b3"),
                NewBuild(repoId, "main", now.AddMinutes(-2), "b2"),
                NewBuild(repoId, "main", now.AddMinutes(-1), "b1")
            });

            var sut = CreateRepo();

            (await sut.GetRepoBuildList(repoId, null, 1, 2))
                .Select(b => b.ItemId).Should().Equal("b1", "b2");
            (await sut.GetRepoBuildList(repoId, null, 2, 2))
                .Select(b => b.ItemId).Should().Equal("b3", "b4");
            (await sut.GetRepoBuildList(repoId, null, 3, 2))
                .Select(b => b.ItemId).Should().Equal("b5");
            (await sut.GetRepoBuildList(repoId, null, 1, 1))
                .Select(b => b.ItemId).Should().Equal("b1");
        }

        // H1c: CreatedDate is not a total order. Two builds share a timestamp and are
        // inserted so that natural order DISAGREES with _id descending - otherwise
        // removing the tiebreaker could still produce the expected order by accident.
        [Fact]
        public async Task GetRepoBuildList_BreaksCreatedDateTiesById()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var sameInstant = DateTime.UtcNow.AddMinutes(-1);

            await builds.InsertManyAsync(new[]
            {
                NewBuild(repoId, "main", sameInstant, "aaa-lowest-id"),
                NewBuild(repoId, "main", sameInstant, "zzz-highest-id")
            });

            var result = await CreateRepo().GetRepoBuildList(repoId, null, 1, 30);

            result.Select(b => b.ItemId).Should().Equal("zzz-highest-id", "aaa-lowest-id");
        }

        // C2: clamping, with enough documents seeded that an UNCLAMPED implementation
        // would visibly return a different count.
        [Fact]
        public async Task GetRepoBuildList_ClampsPageSizeAboveTheMaximum()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var now = DateTime.UtcNow;

            await builds.InsertManyAsync(Enumerable.Range(0, 101)
                .Select(i => NewBuild(repoId, "main", now.AddSeconds(-i))));

            var result = await CreateRepo().GetRepoBuildList(repoId, null, 1, 5000);

            result.Should().HaveCount(100);
        }

        [Fact]
        public async Task GetRepoBuildList_ClampsPageSizeBelowTheMinimum()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var now = DateTime.UtcNow;

            await builds.InsertManyAsync(new[]
            {
                NewBuild(repoId, "main", now.AddMinutes(-1), "min-newest"),
                NewBuild(repoId, "main", now.AddMinutes(-2), "min-older")
            });

            var result = await CreateRepo().GetRepoBuildList(repoId, null, 1, 0);

            result.Select(b => b.ItemId).Should().Equal("min-newest");
        }

        [Fact]
        public async Task GetRepoBuildList_ClampsANegativePageNumberToTheFirstPage()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            var now = DateTime.UtcNow;

            await builds.InsertManyAsync(new[]
            {
                NewBuild(repoId, "main", now.AddMinutes(-1), "neg-newest"),
                NewBuild(repoId, "main", now.AddMinutes(-2), "neg-older")
            });

            var result = await CreateRepo().GetRepoBuildList(repoId, null, -5, 1);

            result.Select(b => b.ItemId).Should().Equal("neg-newest");
        }

        // C2: (pageNumber - 1) * pageSize overflows int near the maximum and lands
        // NEGATIVE, which is exactly the negative skip the clamp exists to prevent. An
        // absurd page must come back empty rather than throwing or wrapping around.
        [Fact]
        public async Task GetRepoBuildList_AnAbsurdPageNumberReturnsNothingRatherThanThrowing()
        {
            var repoId = Guid.NewGuid().ToString("N");
            var builds = _fixture.Collection<Build>("Builds");
            await builds.InsertOneAsync(NewBuild(repoId, "main", DateTime.UtcNow));

            var result = await CreateRepo().GetRepoBuildList(repoId, null, int.MaxValue, 30);

            result.Should().BeEmpty();
        }

        // C5 at the repository level: a repo with no builds is an empty list, not null.
        [Fact]
        public async Task GetRepoBuildList_RepoWithNoBuilds_ReturnsEmptyNotNull()
        {
            var result = await CreateRepo().GetRepoBuildList(
                Guid.NewGuid().ToString("N"), null, 1, 30);

            result.Should().NotBeNull();
            result.Should().BeEmpty();
        }

        [Fact]
        public async Task UpdateRepo_Request_SetsFields()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            var ok = await sut.UpdateRepo(new RepoUpdateRequest
            {
                RepoId = repo.ItemId,
                DeploymentType = "Auto",
                LastDeploymentStatus = "Success",
                LastDeploymentDate = DateTime.UtcNow
            });

            ok.Should().BeTrue();
            var fetched = await sut.GetRepo(repo.ItemId);
            fetched.DeploymentType.Should().Be("Auto");
            fetched.CustomDeploymentUrl.Should().Be(repo.CustomDeploymentUrl);
            fetched.LastDeploymentStatus.Should().Be("Success");
        }

        [Fact]
        public async Task UpdateRepo_Request_NoFields_ReturnsFalse()
        {
            var ok = await CreateRepo().UpdateRepo(new RepoUpdateRequest { RepoId = Guid.NewGuid().ToString("N") });
            ok.Should().BeFalse();
        }

        [Fact]
        public async Task UpdateRepo_RequestWithTenant_UpdatesMatched()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            var ok = await sut.UpdateRepo(new RepoUpdateRequest { RepoId = repo.ItemId, DeploymentType = "Auto" }, "tenant");
            ok.Should().BeTrue();
        }

        [Fact]
        public async Task UpdateRepo_Entity_ReplacesDocument()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            repo.Branch = "develop";
            var ok = await sut.UpdateRepo(repo);
            ok.Should().BeTrue();
            (await sut.GetRepo(repo.ItemId)).Branch.Should().Be("develop");
        }

        [Fact]
        public async Task UpdateRepoDependencyTrackProjectUuid_Sets()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            var ok = await sut.UpdateRepoDependencyTrackProjectUuid(repo.ItemId, "uuid-123", "tenant");
            ok.Should().BeTrue();
            (await sut.GetRepo(repo.ItemId)).DependencyTrackProjectUuid.Should().Be("uuid-123");
        }

        [Fact]
        public async Task UpdateRepoGithubWebhookActive_SetsOnlyActive()
        {
            var repo = NewRepo();
            repo.GithubWebhook = new GithubWebhook
            {
                Id = 701708552,
                Name = "web",
                Active = false,
                Events = new List<string> { "push" },
                Config = new Config { Url = "https://hook/tenant", ContentType = "json", InsecureSsl = "0" }
            };
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            (await sut.UpdateRepoGithubWebhookActive(repo.ItemId, true)).Should().BeTrue();

            var fetched = await sut.GetRepo(repo.ItemId);
            fetched.GithubWebhook.Active.Should().BeTrue();
            fetched.GithubWebhook.Should().BeEquivalentTo(repo.GithubWebhook, o => o.Excluding(w => w.Active));
            fetched.DeploymentType.Should().Be(repo.DeploymentType);
            fetched.Branch.Should().Be(repo.Branch);
        }

        [Fact]
        public async Task UpdateRepoGithubWebhookActive_SameStateAgain_StillSucceeds()
        {
            var repo = NewRepo();
            repo.GithubWebhook = new GithubWebhook { Id = 1, Active = true };
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            (await sut.UpdateRepoGithubWebhookActive(repo.ItemId, true)).Should().BeTrue();
        }

        [Fact]
        public async Task UpdateRepoGithubWebhookActive_RepoWithoutAHook_ReturnsFalseAndLeavesItAlone()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            (await sut.UpdateRepoGithubWebhookActive(repo.ItemId, true)).Should().BeFalse();
            (await sut.GetRepo(repo.ItemId)).GithubWebhook.Should().BeNull();
        }

        [Fact]
        public async Task UpdateRepoGithubWebhookActive_UnknownRepo_ReturnsFalse()
        {
            (await CreateRepo().UpdateRepoGithubWebhookActive(Guid.NewGuid().ToString("N"), true)).Should().BeFalse();
        }

        // ---- Custom domain reservations (RepoCustomDomains, root database) ----

        private static RepoCustomDomain Row(string projectId, string repoId, string stored) => new()
        {
            ItemId = Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            RepoId = repoId,
            ProjectEnv = "prod",
            RepoUrl = "https://github.com/org/app",
            CustomDeploymentDomain = stored
        };

        private static string UniqueHost(string prefix = "app") => $"{prefix}-{Guid.NewGuid():N}.example.com";

        private IMongoCollection<RepoCustomDomain> Reservations => _fixture.Collection<RepoCustomDomain>("RepoCustomDomains");

        private static void SetTenant(string tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId, new[] { "role" }, "user-1", true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", tenantId));

        // H2: rows go into the root RepoCustomDomains collection as given.
        [Fact]
        public async Task InsertRepoCustomDomains_ThenFindOwnRows_RoundTrips()
        {
            var sut = CreateRepo();
            var projectId = Guid.NewGuid().ToString("N");
            var repoId = Guid.NewGuid().ToString("N");
            var other = Guid.NewGuid().ToString("N");
            var host = UniqueHost();
            await sut.InsertRepoCustomDomainsAsync([Row(projectId, repoId, "https://" + host), Row(projectId, other, "https://" + UniqueHost())]);

            var own = await sut.FindRepoCustomDomainsAsync(projectId, [repoId], []);

            own.Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                ProjectId = projectId,
                RepoId = repoId,
                ProjectEnv = "prod",
                RepoUrl = "https://github.com/org/app",
                CustomDeploymentDomain = "https://" + host
            });
        }

        [Fact]
        public async Task InsertAndDelete_EmptyInputs_AreNoOps()
        {
            var sut = CreateRepo();
            await sut.InsertRepoCustomDomainsAsync([]);
            await sut.DeleteRepoCustomDomainsAsync([]);
            (await sut.FindRepoCustomDomainsAsync("p", [], [])).Should().BeEmpty();
        }

        // C6, C22: a host matches its rows in every stored form, in any project, and nothing else.
        [Fact]
        public async Task FindRepoCustomDomains_ByHost_MatchesEveryStoredFormInAnyProject()
        {
            var sut = CreateRepo();
            var host = UniqueHost();
            var upper = host.ToUpperInvariant();
            var variants = new[] { host, "https://" + host, "HTTPS://" + upper + "/", "https://" + host + ".", "http://" + host + "./" };
            var rows = variants.Select(v => Row(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), v)).ToList();
            var unrelated = Row(Guid.NewGuid().ToString("N"), "x", "https://sub." + host);
            var lookalike = Row(Guid.NewGuid().ToString("N"), "y", "https://" + host + ".evil.com");
            await sut.InsertRepoCustomDomainsAsync([.. rows, unrelated, lookalike]);

            var found = await sut.FindRepoCustomDomainsAsync("some-project", [], [host]);

            found.Select(r => r.ItemId).Should().BeEquivalentTo(rows.Select(r => r.ItemId));
        }

        [Fact]
        public async Task FindRepoCustomDomains_OwnRowsOrHosts_InOneQuery()
        {
            var sut = CreateRepo();
            var projectId = Guid.NewGuid().ToString("N");
            var repoId = Guid.NewGuid().ToString("N");
            var host = UniqueHost();
            var own = Row(projectId, repoId, "https://" + UniqueHost());
            var elsewhere = Row(Guid.NewGuid().ToString("N"), "other", "https://" + host);
            var sameRepoIdOtherProject = Row(Guid.NewGuid().ToString("N"), repoId, "https://" + UniqueHost());
            await sut.InsertRepoCustomDomainsAsync([own, elsewhere, sameRepoIdOtherProject]);

            var found = await sut.FindRepoCustomDomainsAsync(projectId, [repoId], [host]);

            found.Select(r => r.ItemId).Should().BeEquivalentTo([own.ItemId, elsewhere.ItemId]);
        }

        // H12/C17 data side: the usage lookup reads only the named project's rows.
        [Fact]
        public async Task FindRepoCustomDomainsByHost_OnlyThatProject_AnyStoredForm()
        {
            var sut = CreateRepo();
            var projectId = Guid.NewGuid().ToString("N");
            var host = UniqueHost();
            var mine = Row(projectId, "r1", "HTTPS://" + host.ToUpperInvariant() + "/");
            var mineLegacy = Row(projectId, "r2", host);
            var otherProject = Row(Guid.NewGuid().ToString("N"), "r3", "https://" + host);
            await sut.InsertRepoCustomDomainsAsync([mine, mineLegacy, otherProject]);

            var found = await sut.FindRepoCustomDomainsByHostAsync(projectId, host);

            found.Select(r => r.ItemId).Should().BeEquivalentTo([mine.ItemId, mineLegacy.ItemId]);
        }

        // H3: delete by row ids, leaving the rest.
        [Fact]
        public async Task DeleteRepoCustomDomains_DeletesOnlyTheGivenIds()
        {
            var sut = CreateRepo();
            var projectId = Guid.NewGuid().ToString("N");
            var keep = Row(projectId, "r1", "https://" + UniqueHost());
            var drop1 = Row(projectId, "r1", "https://" + UniqueHost());
            var drop2 = Row(projectId, "r1", "https://" + UniqueHost());
            await sut.InsertRepoCustomDomainsAsync([keep, drop1, drop2]);

            await sut.DeleteRepoCustomDomainsAsync([drop1.ItemId, drop2.ItemId]);

            (await sut.FindRepoCustomDomainsAsync(projectId, ["r1"], [])).Select(r => r.ItemId).Should().Equal(keep.ItemId);
        }

        // H10: archiving frees the repository's rows in its project, and nobody else's.
        [Fact]
        public async Task ArchiveRepo_FreesOnlyThatRepositorysRowsInItsProject()
        {
            var sut = CreateRepo();
            var repo = NewRepo();
            await sut.SaveRepo(repo);
            var projectId = repo.ProjectId;
            var own1 = Row(projectId, repo.ItemId, "https://" + UniqueHost());
            var own2 = Row(projectId, repo.ItemId, UniqueHost());
            var sibling = Row(projectId, "sibling-repo", "https://" + UniqueHost());
            var sameIdOtherProject = Row(Guid.NewGuid().ToString("N"), repo.ItemId, "https://" + UniqueHost());
            await sut.InsertRepoCustomDomainsAsync([own1, own2, sibling, sameIdOtherProject]);

            (await sut.ArchiveRepo(repo.ItemId, projectId)).Should().BeTrue();

            var left = await Reservations.Find(r => r.ItemId == own1.ItemId || r.ItemId == own2.ItemId
                                                    || r.ItemId == sibling.ItemId || r.ItemId == sameIdOtherProject.ItemId).ToListAsync();
            left.Select(r => r.ItemId).Should().BeEquivalentTo([sibling.ItemId, sameIdOtherProject.ItemId]);
        }

        [Fact]
        public async Task ArchiveRepo_ThroughTheProjectOverload_AlsoFreesTheRows()
        {
            var sut = CreateRepo();
            var repo = NewRepo();
            await sut.SaveRepo(repo);
            var own = Row(repo.ProjectId, repo.ItemId, "https://" + UniqueHost());
            await sut.InsertRepoCustomDomainsAsync([own]);

            var project = new Tenant { TenantId = repo.ProjectId, DbConnectionString = "mongodb://unused", DBName = "unused", JwtTokenParameters = null! };
            (await sut.ArchiveRepo(repo.ItemId, project)).Should().BeTrue();

            (await Reservations.Find(r => r.ItemId == own.ItemId).AnyAsync()).Should().BeFalse();
        }

        [Fact]
        public async Task ArchiveRepo_UnknownRepo_FreesNothing()
        {
            var sut = CreateRepo();
            var projectId = Guid.NewGuid().ToString("N");
            var row = Row(projectId, "never-saved", "https://" + UniqueHost());
            await sut.InsertRepoCustomDomainsAsync([row]);

            (await sut.ArchiveRepo("never-saved", projectId)).Should().BeFalse();

            (await Reservations.Find(r => r.ItemId == row.ItemId).AnyAsync()).Should().BeTrue();
        }

        // A7: the archive already happened; a failing reservation delete is logged and the result stays true.
        [Fact]
        public async Task ArchiveRepo_ReservationDeleteFails_StillReturnsTrue_AndLogs()
        {
            var repo = NewRepo();
            await CreateRepo().SaveRepo(repo);
            var logger = new XUnitTest.TestDoubles.ListLogger<RepoRepository>();
            var sut = new RepoRepository(new FailingRootProvider(_fixture.DbContextProvider, "root"), _config, logger,
                new Mock<IBlocksSecret>().Object, new XUnitTest.TestDoubles.PassThroughReleaseDataAccess());

            (await sut.ArchiveRepo(repo.ItemId, repo.ProjectId)).Should().BeTrue();

            (await CreateRepo().GetRepo(repo.ItemId)).Should().BeNull("the archive itself was written");
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains(repo.ItemId)
                                                      && e.Exception is MongoException);
        }

        /// <summary>The real database for every tenant, except the root one, whose collections throw on every call.</summary>
        private sealed class FailingRootProvider : IDbContextProvider
        {
            private readonly IDbContextProvider _inner;
            private readonly string _rootId;

            public FailingRootProvider(IDbContextProvider inner, string rootId) => (_inner, _rootId) = (inner, rootId);

            public IMongoDatabase GetDatabase(string tenantId) => tenantId == _rootId ? Failing() : _inner.GetDatabase(tenantId);
            public IMongoDatabase GetDatabase() => _inner.GetDatabase();
            public IMongoDatabase GetDatabase(string connectionString, string databaseName, bool isCacheRefreshed = false) =>
                _inner.GetDatabase(connectionString, databaseName, isCacheRefreshed);
            public IMongoCollection<T> GetCollection<T>(string collectionName) => _inner.GetCollection<T>(collectionName);
            public IMongoCollection<T> GetCollection<T>(string tenantId, string collectionName) => _inner.GetCollection<T>(tenantId, collectionName);

            private static IMongoDatabase Failing()
            {
                var collection = new Mock<IMongoCollection<RepoCustomDomain>>();
                collection.Setup(c => c.DeleteManyAsync(It.IsAny<FilterDefinition<RepoCustomDomain>>(), It.IsAny<System.Threading.CancellationToken>()))
                    .ThrowsAsync(new MongoException("root database unavailable"));
                var database = new Mock<IMongoDatabase>();
                database.Setup(d => d.GetCollection<RepoCustomDomain>(It.IsAny<string>(), It.IsAny<MongoCollectionSettings>())).Returns(collection.Object);
                return database.Object;
            }
        }

        // H1, H4 on MongoDB: the Genesis 4.7.0 list field round-trips, with the primary mirrored.
        [Fact]
        public async Task UpdateRepoCustomDomains_RoundTripsTheListAndMirrorsThePrimary()
        {
            var sut = CreateRepo();
            var repo = NewRepo();
            repo.CustomDeploymentUrl = "https://legacy.example.com";
            repo.IsCustomDomainOnly = true;
            await sut.SaveRepo(repo);
            SetTenant(repo.ProjectId);
            try
            {
                var result = await sut.UpdateRepoCustomDomainsAsync(repo.ItemId, ["https://app.selise.club", "https://app.townsquare11.com"]);

                result.Should().BeEquivalentTo(new BulkOperationSummary { RequestedCount = 1, MatchedCount = 1, ModifiedCount = 1, IsAcknowledged = true });
                var stored = await sut.GetRepo(repo.ItemId);
                stored.CustomDeploymentUrls.Should().Equal("https://app.selise.club", "https://app.townsquare11.com");
                stored.CustomDeploymentUrl.Should().Be("https://app.selise.club");
                stored.IsCustomDomainOnly.Should().BeTrue("the flag is only reset when the list becomes empty");
                var raw = await _fixture.Collection<BsonDocument>("Repos").Find(new BsonDocument("_id", repo.ItemId)).FirstAsync();
                raw["CustomDeploymentUrls"].AsBsonArray.Select(v => v.AsString).Should().Equal("https://app.selise.club", "https://app.townsquare11.com");

                // H4, example 6: an empty list clears the primary and the custom-only flag.
                (await sut.UpdateRepoCustomDomainsAsync(repo.ItemId, [])).ModifiedCount.Should().Be(1);
                stored = await sut.GetRepo(repo.ItemId);
                stored.CustomDeploymentUrls.Should().BeEmpty();
                stored.CustomDeploymentUrl.Should().BeNull();
                stored.IsCustomDomainOnly.Should().BeFalse();
            }
            finally
            {
                BlocksContext.ClearContext();
            }
        }

        [Fact]
        public async Task UpdateRepoCustomDomains_AnotherProjectOrArchived_MatchesNothing()
        {
            var sut = CreateRepo();
            var repo = NewRepo();
            await sut.SaveRepo(repo);
            var archived = NewRepo(repo.ProjectId);
            await sut.SaveRepo(archived);
            await Archive(sut, archived);
            try
            {
                SetTenant(Guid.NewGuid().ToString("N"));
                (await sut.UpdateRepoCustomDomainsAsync(repo.ItemId, ["https://a.example.com"])).MatchedCount.Should().Be(0);

                SetTenant(repo.ProjectId);
                (await sut.UpdateRepoCustomDomainsAsync(archived.ItemId, ["https://a.example.com"])).MatchedCount.Should().Be(0);
                (await sut.UpdateRepoCustomDomainsAsync("no-such-repo", ["https://a.example.com"])).MatchedCount.Should().Be(0);
            }
            finally
            {
                BlocksContext.ClearContext();
            }

            (await sut.GetRepo(repo.ItemId)).CustomDeploymentUrls.Should().BeNullOrEmpty();
        }

        [Fact]
        public async Task GetProjectPeopleList_ReturnsUserIds()
        {
            var tenantId = Guid.NewGuid().ToString("N");
            var people = _fixture.Collection<ProjectPeople>("ProjectPeoples");
            await people.InsertOneAsync(new ProjectPeople { ItemId = Guid.NewGuid().ToString("N"), TenantId = tenantId, UserId = "user-x" });

            var result = await CreateRepo().GetProjectPeopleList(tenantId);
            result.Should().Contain("user-x");
        }

        [Fact]
        public async Task GetDeploySettings_ResolvesProviderRegionMachine()
        {
            var providers = _fixture.Collection<HostingProvider>("HostingProviders");
            var hpId = MongoDB.Bson.ObjectId.GenerateNewId().ToString();
            var regionId = MongoDB.Bson.ObjectId.GenerateNewId().ToString();
            var machineId = MongoDB.Bson.ObjectId.GenerateNewId().ToString();
            await providers.InsertOneAsync(new HostingProvider
            {
                Id = hpId,
                Name = "aws",
                Status = "Active",
                Region = new List<Region>
                {
                    new()
                    {
                        Id = regionId,
                        Name = "us-east",
                        MachineSpecs = new List<MachineConfig> { new() { Id = machineId, Ram = "8G", CPU = "4" } }
                    }
                }
            });

            var result = await CreateRepo().GetDeploySettings(hpId, regionId, machineId);
            result.Should().NotBeNull();
            result.MachineConfig.Id.Should().Be(machineId);
        }

        [Fact]
        public async Task GetDeploySettings_MissingProvider_ReturnsNull()
        {
            var result = await CreateRepo().GetDeploySettings("nope", "r", "m");
            result.Should().BeNull();
        }

        [Fact]
        public async Task GetReposWithBuildsAsync_JoinsBuilds()
        {
            var userId = Guid.NewGuid().ToString("N");
            var projectId = Guid.NewGuid().ToString("N");
            var repo = NewRepo(projectId, userId);
            var sut = CreateRepo();
            await sut.SaveRepo(repo);
            await _fixture.Collection<Build>("Builds").InsertOneAsync(new Build
            {
                ItemId = Guid.NewGuid().ToString("N"),
                RepoId = repo.ItemId,
                BlocksUserId = userId,
                RepoName = repo.RepoName
            });

            BlocksContext.SetContext(BlocksContext.Create(
                "tenant", new[] { "role" }, userId, true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", "tenant"));
            try
            {
                var result = await sut.GetReposWithBuildsAsync(projectId);
                result.Should().ContainSingle(r => r.ItemId == repo.ItemId);
                result.First(r => r.ItemId == repo.ItemId).Builds.Should().HaveCount(1);
            }
            finally
            {
                BlocksContext.ClearContext();
            }
        }

        /// <summary>
        /// Archives an already-saved repo the way the write paths do, through the full-document replace,
        /// so the flag lands in Mongo exactly as production would write it.
        /// </summary>
        private static async Task Archive(RepoRepository sut, Repo repo)
        {
            repo.IsArchived = true;
            (await sut.UpdateRepo(repo)).Should().BeTrue();
        }

        [Fact]
        public async Task GetRepo_SkipsAnArchivedRepository()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);
            (await sut.GetRepo(repo.ItemId)).Should().NotBeNull();

            await Archive(sut, repo);

            (await sut.GetRepo(repo.ItemId)).Should().BeNull();
            (await sut.GetRepo(repo.ItemId, "any-tenant")).Should().BeNull();
        }

        [Fact]
        public async Task GetRepoByBranch_SkipsAnArchivedRepository()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);
            await Archive(sut, repo);

            (await sut.GetRepoByBranch("tenant", repo.RepoName, "main")).Should().BeNull();
        }

        [Fact]
        public async Task GetRepos_ExcludesArchivedRepositories()
        {
            var projectId = Guid.NewGuid().ToString("N");
            var live = NewRepo(projectId);
            var archived = NewRepo(projectId);
            var sut = CreateRepo();
            await sut.SaveRepo(live);
            await sut.SaveRepo(archived);
            await Archive(sut, archived);

            var all = await sut.GetRepos();

            all.Select(r => r.ItemId).Should().Contain(live.ItemId).And.NotContain(archived.ItemId);
        }

        /// <summary>
        /// Repos written before IsArchived existed carry no such key. The read filter is Ne(true) rather than
        /// Eq(false) precisely so those documents keep showing up; an equality filter would hide every one of them.
        /// </summary>
        [Fact]
        public async Task GetRepos_StillReturnsDocumentsWrittenBeforeTheArchiveFlagExisted()
        {
            var legacyId = Guid.NewGuid().ToString("N");
            var projectId = Guid.NewGuid().ToString("N");
            await _fixture.Collection<BsonDocument>("Repos").InsertOneAsync(new BsonDocument
            {
                { "_id", legacyId },
                { "ProjectId", projectId },
                { "RepoName", "org/legacy" },
                { "Branch", "main" }
            });

            var fetched = await CreateRepo().GetRepo(legacyId);

            fetched.Should().NotBeNull();
            fetched.IsArchived.Should().BeFalse();
            (await CreateRepo().GetRepos()).Select(r => r.ItemId).Should().Contain(legacyId);
        }

        /// <summary>
        /// The queue-driven teardown reads a project's repositories out of that project's own tenant
        /// database, with no ambient tenant context, so this pins the tenant scoping and the resource filter.
        ///
        /// Unlike every other read, archived repositories are deliberately included: blocks-os archives
        /// before it publishes the delete, so filtering them out would leave their namespaces running.
        /// </summary>
        [Fact]
        public async Task GetProjectRepos_ReturnsEveryRepoOfTheProjectIncludingArchivedOnes()
        {
            var projectId = Guid.NewGuid().ToString("N");
            var sut = CreateRepo();

            var first = NewRepo(projectId);
            first.SourceRepoId = "res-1";
            var second = NewRepo(projectId);
            second.SourceRepoId = "res-2";
            var archived = NewRepo(projectId);
            archived.SourceRepoId = "res-3";
            var otherProject = NewRepo();
            otherProject.SourceRepoId = "res-1";

            foreach (var repo in new[] { first, second, archived, otherProject })
                await sut.SaveRepo(repo);
            await Archive(sut, archived);

            var all = await sut.GetProjectRepos(projectId);
            all.Select(r => r.ItemId).Should()
               .BeEquivalentTo(new[] { first.ItemId, second.ItemId, archived.ItemId });
            all.Should().ContainSingle(r => r.ItemId == archived.ItemId && r.IsArchived);

            var narrowed = await sut.GetProjectRepos(projectId, "res-2");
            narrowed.Select(r => r.ItemId).Should().Equal(second.ItemId);

            // An archived repository is still reachable by its resource id - that is the teardown case.
            (await sut.GetProjectRepos(projectId, "res-3")).Select(r => r.ItemId).Should().Equal(archived.ItemId);
            (await sut.GetProjectRepos(projectId, "no-such-resource")).Should().BeEmpty();
        }

        /// <summary>
        /// Archiving hides a repository from every user-facing read. GetProjectRepos is the one exception,
        /// and is asserted separately above.
        /// </summary>
        [Fact]
        public async Task ArchiveRepo_HidesTheRepoFromEveryUserFacingRead()
        {
            var repo = NewRepo();
            var sut = CreateRepo();
            await sut.SaveRepo(repo);

            (await sut.ArchiveRepo(repo.ItemId, "any-tenant")).Should().BeTrue();

            (await sut.GetRepo(repo.ItemId)).Should().BeNull();
            (await sut.GetRepo(repo.ItemId, "any-tenant")).Should().BeNull();
            (await sut.GetRepos()).Select(r => r.ItemId).Should().NotContain(repo.ItemId);
        }

        [Fact]
        public async Task ArchiveRepo_UnknownRepo_ReturnsFalse()
        {
            (await CreateRepo().ArchiveRepo("no-such-repo", "any-tenant")).Should().BeFalse();
        }

        [Fact]
        public async Task GetReposWithBuildsAsync_ExcludesArchivedRepositories()
        {
            var userId = Guid.NewGuid().ToString("N");
            var projectId = Guid.NewGuid().ToString("N");
            var live = NewRepo(projectId, userId);
            var archived = NewRepo(projectId, userId);
            var sut = CreateRepo();
            await sut.SaveRepo(live);
            await sut.SaveRepo(archived);
            await Archive(sut, archived);

            BlocksContext.SetContext(BlocksContext.Create(
                "tenant", new[] { "role" }, userId, true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", "tenant"));
            try
            {
                var result = await sut.GetReposWithBuildsAsync(projectId);

                result.Select(r => r.ItemId).Should().Contain(live.ItemId).And.NotContain(archived.ItemId);
            }
            finally
            {
                BlocksContext.ClearContext();
            }
        }
    }
}
