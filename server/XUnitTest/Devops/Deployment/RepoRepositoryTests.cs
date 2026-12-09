using Blocks.Genesis.Entities.Release;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.RepositoryServices;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Moq;
using Xunit;

namespace XUnitTest.Devops.Deployment
{
    /// <summary>
    /// Unit tests for <see cref="RepoRepository"/>. Two behaviours matter beyond the plain reads and
    /// writes: the partial update only touches the fields the request actually carries, and the
    /// custom-domain bulk write skips incomplete rows and reports what it did. Both are pinned here,
    /// together with the failure answers, since a build must not fall over when Mongo does.
    /// </summary>
    public class RepoRepositoryTests : IDisposable
    {
        private readonly Mock<IDbContextProvider> _provider = new();
        private readonly Mock<IMongoCollection<Repo>> _repos = new();
        private readonly Mock<IMongoDatabase> _tenantDb = new();
        private readonly Mock<IMongoCollection<Repo>> _tenantRepos = new();
        private readonly RepoRepository _sut;

        public RepoRepositoryTests()
        {
            BlocksContext.IsTestMode = true;
            _provider.Setup(p => p.GetCollection<Repo>("Repos")).Returns(_repos.Object);
            _provider.Setup(p => p.GetDatabase(It.IsAny<string>())).Returns(_tenantDb.Object);
            _tenantDb.Setup(d => d.GetCollection<Repo>("Repos", null)).Returns(_tenantRepos.Object);

            _sut = new RepoRepository(
                _provider.Object,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>()).Build(),
                new Mock<ILogger<RepoRepository>>().Object,
                new Mock<IBlocksSecret>().Object,
                new XUnitTest.TestDoubles.PassThroughReleaseDataAccess());
        }

        public void Dispose()
        {
            BlocksContext.SetContext(null);
            BlocksContext.IsTestMode = false;
        }

        private static void SetTenant(string tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId, new[] { "role" }, "user-1", true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", tenantId));

        private void SetupFind(params Repo[] documents)
        {
            var cursor = new Mock<IAsyncCursor<Repo>>();
            cursor.SetupSequence(c => c.MoveNextAsync(It.IsAny<CancellationToken>()))
                  .ReturnsAsync(documents.Length > 0)
                  .ReturnsAsync(false);
            cursor.SetupGet(c => c.Current).Returns(documents);

            _repos.Setup(c => c.FindAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<FindOptions<Repo, Repo>>(),
                      It.IsAny<CancellationToken>()))
                  .ReturnsAsync(cursor.Object);
        }

        /// <summary>
        /// The existence probe in SaveRepo goes through AnyAsync, which projects to a BsonDocument
        /// rather than to the entity, so it needs a cursor of its own.
        /// </summary>
        private void SetupExists(bool exists)
        {
            var cursor = new Mock<IAsyncCursor<MongoDB.Bson.BsonDocument>>();
            cursor.SetupSequence(c => c.MoveNextAsync(It.IsAny<CancellationToken>()))
                  .ReturnsAsync(exists)
                  .ReturnsAsync(false);
            cursor.SetupGet(c => c.Current)
                  .Returns(exists ? new[] { new MongoDB.Bson.BsonDocument() } : []);

            _repos.Setup(c => c.FindAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<FindOptions<Repo, MongoDB.Bson.BsonDocument>>(),
                      It.IsAny<CancellationToken>()))
                  .ReturnsAsync(cursor.Object);
        }

        private void SetupUpdateOne(long matched, long modified) =>
            _repos.Setup(c => c.UpdateOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(),
                      It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new UpdateResult.Acknowledged(matched, modified, null));

        [Fact]
        public async Task GetRepo_ReturnsTheMatchingRepository()
        {
            SetupFind(new Repo { ItemId = "repo-1", RepoName = "web" });

            var result = await _sut.GetRepo("repo-1");

            result.Should().NotBeNull();
            result!.RepoName.Should().Be("web");
        }

        [Fact]
        public async Task GetRepo_ReturnsNullForAnUnknownId()
        {
            SetupFind();

            (await _sut.GetRepo("gone")).Should().BeNull();
        }

        [Fact]
        public async Task SaveRepo_InsertsARepositoryThatIsNotAlreadyRegistered()
        {
            SetupExists(false);
            var repo = new Repo { ProjectId = "proj-1", RepoName = "web" };
            _repos.Setup(c => c.InsertOneAsync(repo, null, It.IsAny<CancellationToken>()))
                  .Returns(Task.CompletedTask);

            await _sut.SaveRepo(repo);

            _repos.Verify(c => c.InsertOneAsync(repo, null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task SaveRepo_DoesNotInsertADuplicateOfTheSameRepoInTheSameProject()
        {
            SetupExists(true);

            await _sut.SaveRepo(new Repo { ProjectId = "proj-1", RepoName = "web" });

            _repos.Verify(c => c.InsertOneAsync(
                It.IsAny<Repo>(), null, It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task UpdateRepo_SetsOnlyTheFieldsTheRequestCarries()
        {
            UpdateDefinition<Repo> applied = null;
            _repos.Setup(c => c.UpdateOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(),
                      It.IsAny<CancellationToken>()))
                  .Callback<FilterDefinition<Repo>, UpdateDefinition<Repo>, UpdateOptions, CancellationToken>(
                      (_, u, _, _) => applied = u)
                  .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            var result = await _sut.UpdateRepo(new RepoUpdateRequest
            {
                RepoId = "repo-1",
                DeploymentType = "Auto",
            });

            result.Should().BeTrue();
            var rendered = applied.Render(new RenderArgs<Repo>(
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).ToString();
            rendered.Should().Contain("DeploymentType");
            // Nothing else was supplied, so nothing else may be overwritten.
            rendered.Should().NotContain("CustomDeploymentUrl");
            rendered.Should().NotContain("DeploySettings");
            rendered.Should().NotContain("IsCustomDomainOnly");
        }

        [Fact]
        public async Task UpdateRepo_WritesIsCustomDomainOnly_WhenTheRequestCarriesIt_EvenFalse()
        {
            UpdateDefinition<Repo> applied = null;
            _repos.Setup(c => c.UpdateOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(),
                      It.IsAny<CancellationToken>()))
                  .Callback<FilterDefinition<Repo>, UpdateDefinition<Repo>, UpdateOptions, CancellationToken>(
                      (_, u, _, _) => applied = u)
                  .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            var result = await _sut.UpdateRepo(new RepoUpdateRequest { RepoId = "repo-1", IsCustomDomainOnly = false });

            result.Should().BeTrue();
            var rendered = applied.Render(new RenderArgs<Repo>(
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).ToString();
            rendered.Should().Contain("\"IsCustomDomainOnly\" : false");
        }

        [Fact]
        public async Task UpdateRepo_CombinesEveryFieldTheRequestCarries()
        {
            UpdateDefinition<Repo> applied = null;
            _repos.Setup(c => c.UpdateOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(),
                      It.IsAny<CancellationToken>()))
                  .Callback<FilterDefinition<Repo>, UpdateDefinition<Repo>, UpdateOptions, CancellationToken>(
                      (_, u, _, _) => applied = u)
                  .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            await _sut.UpdateRepo(new RepoUpdateRequest
            {
                RepoId = "repo-1",
                deploySettings = new DeploySettings(),
                DeploymentType = "Auto",
                IsCustomDomainOnly = true,
                LastDeploymentStatus = "Succeeded",
                LastDeploymentDate = DateTime.UtcNow,
            });

            var rendered = applied.Render(new RenderArgs<Repo>(
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).ToString();
            rendered.Should().Contain("DeploySettings");
            rendered.Should().Contain("DeploymentType");
            rendered.Should().Contain("IsCustomDomainOnly");
            rendered.Should().Contain("LastDeploymentStatus");
            rendered.Should().Contain("LastDeploymentDate");
        }

        // The custom domain is set only through repo-update, which refuses blocked and taken domains;
        // a settings body that carries one (as the Settings modal and any hand-made request may) never writes it.
        [Fact]
        public async Task UpdateRepo_ASettingsBodyCarryingACustomDomain_NeverWritesIt()
        {
            UpdateDefinition<Repo> applied = null;
            _repos.Setup(c => c.UpdateOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(),
                      It.IsAny<CancellationToken>()))
                  .Callback<FilterDefinition<Repo>, UpdateDefinition<Repo>, UpdateOptions, CancellationToken>(
                      (_, u, _, _) => applied = u)
                  .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            await _sut.UpdateRepo(SettingsBody("{\"repoId\":\"repo-1\",\"deploymentType\":\"Auto\",\"customDomain\":\"web.other.com\"}"));

            var rendered = applied.Render(new RenderArgs<Repo>(
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).ToString();
            rendered.Should().Contain("DeploymentType");
            rendered.Should().NotContain("CustomDeploymentUrl");
            rendered.Should().NotContain("web.other.com");
        }

        [Fact]
        public async Task UpdateRepo_ASettingsBodyCarryingOnlyACustomDomain_WritesNothing()
        {
            var result = await _sut.UpdateRepo(SettingsBody("{\"repoId\":\"repo-1\",\"customDomain\":\"web.other.com\"}"));

            result.Should().BeFalse();
            _repos.Verify(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<Repo>>(),
                It.IsAny<UpdateDefinition<Repo>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>The request as the API binds a repo-settings-update body.</summary>
        private static RepoUpdateRequest SettingsBody(string json) =>
            System.Text.Json.JsonSerializer.Deserialize<RepoUpdateRequest>(json,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        [Fact]
        public async Task UpdateRepo_RefusesARequestThatChangesNothing()
        {
            var result = await _sut.UpdateRepo(new RepoUpdateRequest { RepoId = "repo-1" });

            result.Should().BeFalse();
            _repos.Verify(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<Repo>>(),
                It.IsAny<UpdateDefinition<Repo>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task UpdateRepo_ReturnsFalseRatherThanThrowingWhenMongoIsUnreachable()
        {
            _repos.Setup(c => c.UpdateOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(),
                      It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(),
                      It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new TimeoutException("mongo unreachable"));

            var result = await _sut.UpdateRepo(new RepoUpdateRequest { RepoId = "repo-1", DeploymentType = "Auto" });

            result.Should().BeFalse();
        }

        [Fact]
        public async Task UpdateRepo_ARefusingValidationRule_ReachesTheCaller_AndNothingIsWritten()
        {
            var refused = new Blocks.Genesis.DataAccess.Rules.DataValidationResult();
            refused.AddError("DeploymentType", "DeploymentType must be Auto or Manual", "Regex");
            var access = new Mock<global::Devops.DomainService.Deployment.Interfaces.IReleaseDataAccess>();
            access.Setup(a => a.EditFilterAsync(It.IsAny<string>(), It.IsAny<FilterDefinition<Repo>>(), It.IsAny<string>(), It.IsAny<string?>()))
                  .ReturnsAsync((string _, FilterDefinition<Repo> f, string _, string? _) => f);
            access.Setup(a => a.CheckUpdateAsync(It.IsAny<string>(), It.IsAny<UpdateDefinition<Repo>>(), It.IsAny<string>(), It.IsAny<string?>()))
                  .ThrowsAsync(new Blocks.Genesis.DataAccess.Rules.DataValidationException(refused));
            var sut = new RepoRepository(_provider.Object,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>()).Build(),
                new Mock<ILogger<RepoRepository>>().Object, new Mock<IBlocksSecret>().Object, access.Object);

            // Not swallowed into "false" like a database error: the caller gets the rule's message.
            var act = () => sut.UpdateRepo(new RepoUpdateRequest { RepoId = "repo-1", DeploymentType = "Sometimes" });

            await act.Should().ThrowAsync<Blocks.Genesis.DataAccess.Rules.DataValidationException>();
            _repos.Verify(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<Repo>>(), It.IsAny<UpdateDefinition<Repo>>(),
                It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task UpdateRepo_ReplacesTheWholeDocumentWhenGivenAnEntity()
        {
            var repo = new Repo { ItemId = "repo-1", RepoName = "web" };
            _repos.Setup(c => c.ReplaceOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(), repo,
                      It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new ReplaceOneResult.Acknowledged(1, 1, null));

            (await _sut.UpdateRepo(repo)).Should().BeTrue();
        }

        [Fact]
        public async Task UpdateRepo_ReportsFailureWhenTheEntityMatchesNothing()
        {
            var repo = new Repo { ItemId = "gone" };
            _repos.Setup(c => c.ReplaceOneAsync(
                      It.IsAny<FilterDefinition<Repo>>(), repo,
                      It.IsAny<ReplaceOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new ReplaceOneResult.Acknowledged(0, 0, null));

            (await _sut.UpdateRepo(repo)).Should().BeFalse();
        }

        // ---- Custom domains ----

        private static MongoDB.Bson.BsonDocument Render(UpdateDefinition<Repo> update) =>
            update.Render(new RenderArgs<Repo>(MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).AsBsonDocument;

        private static MongoDB.Bson.BsonDocument Render(FilterDefinition<Repo> filter) =>
            filter.Render(new RenderArgs<Repo>(MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry));

        private (List<UpdateDefinition<Repo>> Updates, List<FilterDefinition<Repo>> Filters) CaptureUpdates(long matched = 1, long modified = 1)
        {
            var updates = new List<UpdateDefinition<Repo>>();
            var filters = new List<FilterDefinition<Repo>>();
            _repos.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Repo>>(), It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                  .Callback<FilterDefinition<Repo>, UpdateDefinition<Repo>, UpdateOptions, CancellationToken>((f, u, _, _) => { filters.Add(f); updates.Add(u); })
                  .ReturnsAsync(new UpdateResult.Acknowledged(matched, modified, null));
            return (updates, filters);
        }

        private RepoRepository WithAccess(global::Devops.DomainService.Deployment.Interfaces.IReleaseDataAccess access) =>
            new(_provider.Object, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["RootTenantId"] = "root" }).Build(),
                new Mock<ILogger<RepoRepository>>().Object, new Mock<IBlocksSecret>().Object, access);

        [Fact]
        public async Task UpdateRepoCustomDomains_SetsTheListAndThePrimary_LeavingTheFlag()
        {
            SetTenant("tenant-b");
            var (updates, filters) = CaptureUpdates();

            var result = await _sut.UpdateRepoCustomDomainsAsync("repo-1", ["https://a.example.com", "https://b.example.com"]);

            result.Should().BeEquivalentTo(new { RequestedCount = 1, MatchedCount = 1, ModifiedCount = 1, IsAcknowledged = true });
            var set = Render(updates.Single())["$set"].AsBsonDocument;
            set["CustomDeploymentUrls"].AsBsonArray.Select(v => v.AsString).Should().Equal("https://a.example.com", "https://b.example.com");
            set["CustomDeploymentUrl"].AsString.Should().Be("https://a.example.com");
            set.Contains("IsCustomDomainOnly").Should().BeFalse();
            // Tenant isolation: ItemId, the caller's project and not archived.
            var filter = Render(filters.Single()).ToString();
            filter.Should().Contain("repo-1").And.Contain("tenant-b").And.Contain("IsArchived");
        }

        [Fact]
        public async Task UpdateRepoCustomDomains_EmptyList_ClearsThePrimaryAndTheCustomOnlyFlag()
        {
            SetTenant("tenant-b");
            var (updates, _) = CaptureUpdates();

            await _sut.UpdateRepoCustomDomainsAsync("repo-1", []);

            var set = Render(updates.Single())["$set"].AsBsonDocument;
            set["CustomDeploymentUrls"].AsBsonArray.Should().BeEmpty();
            set["CustomDeploymentUrl"].IsBsonNull.Should().BeTrue();
            set["IsCustomDomainOnly"].AsBoolean.Should().BeFalse();
        }

        [Fact]
        public async Task UpdateRepoCustomDomains_MatchesNothing_ReportsMatched0()
        {
            SetTenant("tenant-b");
            CaptureUpdates(matched: 0, modified: 0);

            var result = await _sut.UpdateRepoCustomDomainsAsync("gone", ["https://a.example.com"]);

            result.MatchedCount.Should().Be(0);
            result.IsAcknowledged.Should().BeTrue();
        }

        [Fact]
        public async Task UpdateRepoCustomDomains_NotAcknowledged_ReportsZeroCounts()
        {
            SetTenant("tenant-b");
            _repos.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Repo>>(), It.IsAny<UpdateDefinition<Repo>>(),
                      It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(UpdateResult.Unacknowledged.Instance);

            var result = await _sut.UpdateRepoCustomDomainsAsync("repo-1", ["https://a.example.com"]);

            result.Should().BeEquivalentTo(new { RequestedCount = 1, MatchedCount = 0, ModifiedCount = 0, IsAcknowledged = false });
        }

        // A8: a denied edit policy no longer reports success after writing; it matches nothing and writes nothing.
        [Fact]
        public async Task UpdateRepoCustomDomains_PolicyDenies_Matched0_AndNoWrite()
        {
            SetTenant("tenant-b");
            var access = new Mock<global::Devops.DomainService.Deployment.Interfaces.IReleaseDataAccess>();
            access.Setup(a => a.EditFilterAsync(It.IsAny<string>(), It.IsAny<FilterDefinition<Repo>>(), It.IsAny<string>(), It.IsAny<string>()))
                  .ReturnsAsync((FilterDefinition<Repo>)null);

            var result = await WithAccess(access.Object).UpdateRepoCustomDomainsAsync("repo-1", ["https://a.example.com"]);

            result.Should().BeEquivalentTo(new { RequestedCount = 1, MatchedCount = 0, ModifiedCount = 0, IsAcknowledged = true });
            _repos.Verify(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Repo>>(), It.IsAny<UpdateDefinition<Repo>>(),
                It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task CanEditRepo_PolicyDenied_IsFalse_WithoutAQuery()
        {
            var access = new Mock<global::Devops.DomainService.Deployment.Interfaces.IReleaseDataAccess>();
            access.Setup(a => a.EditFilterAsync("Repo", It.IsAny<FilterDefinition<Repo>>(), "RepoRepository.UpdateRepoCustomDomains", null))
                  .ReturnsAsync((FilterDefinition<Repo>)null);

            (await WithAccess(access.Object).CanEditRepoAsync("repo-1")).Should().BeFalse();
            _repos.Verify(c => c.CountDocumentsAsync(It.IsAny<FilterDefinition<Repo>>(), It.IsAny<CountOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        // C8: a row policy ("only my repositories") denies by matching nothing, not by returning null.
        [Theory]
        [InlineData(1L, true)]
        [InlineData(0L, false)]
        public async Task CanEditRepo_RowPolicy_IsTriedAgainstTheRepository(long matching, bool allowed)
        {
            SetTenant("tenant-b");
            var access = new Mock<global::Devops.DomainService.Deployment.Interfaces.IReleaseDataAccess>();
            access.Setup(a => a.EditFilterAsync("Repo", It.IsAny<FilterDefinition<Repo>>(), "RepoRepository.UpdateRepoCustomDomains", null))
                  .ReturnsAsync((string _, FilterDefinition<Repo> f, string _, string _) => f);
            CountOptions options = null;
            _repos.Setup(c => c.CountDocumentsAsync(It.IsAny<FilterDefinition<Repo>>(), It.IsAny<CountOptions>(), It.IsAny<CancellationToken>()))
                  .Callback<FilterDefinition<Repo>, CountOptions, CancellationToken>((_, o, _) => options = o)
                  .ReturnsAsync(matching);

            (await WithAccess(access.Object).CanEditRepoAsync("repo-1")).Should().Be(allowed);
            options.Limit.Should().Be(1);
        }

        // P5 / H10: a successful archive makes exactly one extra delete, scoped to the repository and its project.
        [Theory]
        [InlineData(1, 1)]
        [InlineData(0, 0)]
        public async Task ArchiveRepo_DeletesTheReservationsOnlyAfterAnArchive(long matched, int deletes)
        {
            var rows = new Mock<IMongoCollection<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>>();
            FilterDefinition<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain> sent = null;
            rows.Setup(c => c.DeleteManyAsync(It.IsAny<FilterDefinition<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>>(), It.IsAny<CancellationToken>()))
                .Callback<FilterDefinition<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>, CancellationToken>((f, _) => sent = f)
                .ReturnsAsync(new DeleteResult.Acknowledged(2));
            _tenantDb.Setup(d => d.GetCollection<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>("RepoCustomDomains", null)).Returns(rows.Object);
            _tenantRepos.Setup(c => c.UpdateOneAsync(It.IsAny<FilterDefinition<Repo>>(), It.IsAny<UpdateDefinition<Repo>>(),
                    It.IsAny<UpdateOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UpdateResult.Acknowledged(matched, matched, null));
            var sut = WithAccess(new XUnitTest.TestDoubles.PassThroughReleaseDataAccess());

            (await sut.ArchiveRepo("repo-1", "tenant-b")).Should().Be(matched == 1);

            rows.Verify(c => c.DeleteManyAsync(It.IsAny<FilterDefinition<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>>(), It.IsAny<CancellationToken>()), Times.Exactly(deletes));
            if (deletes == 1)
            {
                var rendered = sent.Render(new RenderArgs<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>(
                    MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<global::Devops.DomainService.Deployment.Entities.RepoCustomDomain>(),
                    MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).ToString();
                rendered.Should().Contain("repo-1").And.Contain("tenant-b");
            }
        }

        [Fact]
        public async Task FindRepoCustomDomains_EmptyInputs_RunsNoQuery()
        {
            var root = new Mock<IMongoDatabase>(MockBehavior.Strict);
            _provider.Setup(p => p.GetDatabase("root")).Returns(root.Object);

            (await WithAccess(new XUnitTest.TestDoubles.PassThroughReleaseDataAccess()).FindRepoCustomDomainsAsync("p", [], []))
                .Should().BeEmpty();

            _provider.Verify(p => p.GetDatabase("root"), Times.Never);
        }

        [Fact]
        public async Task InsertAndDelete_EmptyInputs_TouchNoDatabase()
        {
            var sut = WithAccess(new XUnitTest.TestDoubles.PassThroughReleaseDataAccess());

            await sut.InsertRepoCustomDomainsAsync([]);
            await sut.DeleteRepoCustomDomainsAsync([]);

            _provider.Verify(p => p.GetDatabase(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task SaveRepo_SwallowsAWriteFailureSoRegistrationStillAnswers()
        {
            SetupExists(false);
            var writeError = (WriteError)Activator.CreateInstance(
                typeof(WriteError),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                null,
                [ServerErrorCategory.DuplicateKey, 11000, "duplicate key", (MongoDB.Bson.BsonDocument)null],
                null);
            _repos.Setup(c => c.InsertOneAsync(It.IsAny<Repo>(), null, It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new MongoWriteException(
                      new MongoDB.Driver.Core.Connections.ConnectionId(
                          new MongoDB.Driver.Core.Servers.ServerId(
                              new MongoDB.Driver.Core.Clusters.ClusterId(1),
                              new System.Net.DnsEndPoint("localhost", 27017))),
                      writeError, null, new Exception("duplicate key")));

            var act = () => _sut.SaveRepo(new Repo { ProjectId = "proj-1", RepoName = "web" });

            await act.Should().NotThrowAsync();
        }

        [Fact]
        public async Task UpdateRepo_ForATenantWritesIntoThatTenantsDatabase()
        {
            _tenantRepos.Setup(c => c.UpdateOneAsync(
                            It.IsAny<FilterDefinition<Repo>>(),
                            It.IsAny<UpdateDefinition<Repo>>(),
                            It.IsAny<UpdateOptions>(),
                            It.IsAny<CancellationToken>()))
                        .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            var result = await _sut.UpdateRepo(
                new RepoUpdateRequest { RepoId = "repo-1", DeploymentType = "Auto" }, "tenant-b");

            result.Should().BeTrue();
            _provider.Verify(p => p.GetDatabase("tenant-b"), Times.Once);
        }

        [Fact]
        public async Task UpdateRepo_ForATenantSetsEveryFieldTheRequestCarries()
        {
            UpdateDefinition<Repo> applied = null;
            _tenantRepos.Setup(c => c.UpdateOneAsync(
                            It.IsAny<FilterDefinition<Repo>>(),
                            It.IsAny<UpdateDefinition<Repo>>(),
                            It.IsAny<UpdateOptions>(),
                            It.IsAny<CancellationToken>()))
                        .Callback<FilterDefinition<Repo>, UpdateDefinition<Repo>, UpdateOptions, CancellationToken>(
                            (_, u, _, _) => applied = u)
                        .ReturnsAsync(new UpdateResult.Acknowledged(1, 1, null));

            await _sut.UpdateRepo(new RepoUpdateRequest
            {
                RepoId = "repo-1",
                deploySettings = new DeploySettings(),
                DeploymentType = "Auto",
                IsCustomDomainOnly = true,
                LastDeploymentStatus = "Succeeded",
                LastDeploymentDate = DateTime.UtcNow,
            }, "tenant-b");

            var rendered = applied.Render(new RenderArgs<Repo>(
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Repo>(),
                MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry)).ToString();
            rendered.Should().Contain("DeploySettings");
            rendered.Should().Contain("DeploymentType");
            rendered.Should().Contain("IsCustomDomainOnly");
            rendered.Should().Contain("LastDeploymentStatus");
            rendered.Should().Contain("LastDeploymentDate");
        }

        [Fact]
        public async Task UpdateRepo_ForATenantRefusesARequestThatChangesNothing()
        {
            var result = await _sut.UpdateRepo(new RepoUpdateRequest { RepoId = "repo-1" }, "tenant-b");

            result.Should().BeFalse();
            _tenantRepos.Verify(c => c.UpdateOneAsync(
                It.IsAny<FilterDefinition<Repo>>(),
                It.IsAny<UpdateDefinition<Repo>>(),
                It.IsAny<UpdateOptions>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task UpdateRepo_ForATenantReportsFailureWhenNothingWasModified()
        {
            _tenantRepos.Setup(c => c.UpdateOneAsync(
                            It.IsAny<FilterDefinition<Repo>>(),
                            It.IsAny<UpdateDefinition<Repo>>(),
                            It.IsAny<UpdateOptions>(),
                            It.IsAny<CancellationToken>()))
                        .ReturnsAsync(new UpdateResult.Acknowledged(1, 0, null));

            var result = await _sut.UpdateRepo(
                new RepoUpdateRequest { RepoId = "repo-1", DeploymentType = "Auto" }, "tenant-b");

            result.Should().BeFalse();
        }

        [Fact]
        public async Task UpdateRepo_ForATenantReturnsFalseRatherThanThrowingWhenMongoIsUnreachable()
        {
            _tenantRepos.Setup(c => c.UpdateOneAsync(
                            It.IsAny<FilterDefinition<Repo>>(),
                            It.IsAny<UpdateDefinition<Repo>>(),
                            It.IsAny<UpdateOptions>(),
                            It.IsAny<CancellationToken>()))
                        .ThrowsAsync(new TimeoutException("mongo unreachable"));

            var result = await _sut.UpdateRepo(
                new RepoUpdateRequest { RepoId = "repo-1", DeploymentType = "Auto" }, "tenant-b");

            result.Should().BeFalse();
        }
}
}
