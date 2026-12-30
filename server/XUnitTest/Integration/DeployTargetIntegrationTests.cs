using Blocks.Genesis;
using Blocks.Genesis.DataAccess;
using Blocks.Genesis.Entities.Data;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.RepositoryServices;
using Devops.DomainService.Shared.Utilities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using Xunit;
using XUnitTest.TestDoubles;

namespace XUnitTest.Integration;

/// <summary>The stored static site / container choice, against a real MongoDB.</summary>
[Collection(MongoIntegrationCollection.Name)]
public sealed class DeployTargetIntegrationTests : IDisposable
{
    private const string SchemaCollection = "SchemaDefinitions";
    private readonly MongoIntegrationFixture _fixture;
    private readonly string _tenant = MongoIntegrationFixture.NewTenantId();

    public DeployTargetIntegrationTests(MongoIntegrationFixture fixture) => _fixture = fixture;

    public void Dispose()
    {
        _fixture.Database.DropCollection(SchemaCollection);
        BlocksContext.ClearContext();
    }

    private RepoRepository Repository(IReleaseDataAccess? access = null) =>
        new(_fixture.DbContextProvider, new ConfigurationBuilder().Build(), NullLogger<RepoRepository>.Instance,
            new Mock<IBlocksSecret>().Object, access ?? new PassThroughReleaseDataAccess());

    private async Task<Repo> StoreStaticSite(bool locked)
    {
        var repo = new Repo
        {
            ItemId = Guid.NewGuid().ToString("N"), ProjectId = _tenant, RepoName = "org/" + Guid.NewGuid().ToString("N"),
            Branch = "main", DeployedNamespace = "ns", DeployTarget = "blob", DeployTargetLocked = locked, DeployedBlobContainer = "site-1",
        };
        await _fixture.Collection<Repo>("Repos").InsertOneAsync(repo);
        return repo;
    }

    private Task<Repo> Stored(Repo repo) => _fixture.Collection<Repo>("Repos").Find(r => r.ItemId == repo.ItemId).SingleAsync();

    [Fact]
    public async Task LockChangesOnlyThatRepository()
    {
        var repo = await StoreStaticSite(locked: false);
        var other = await StoreStaticSite(locked: false);

        (await Repository().LockDeployTargetAsync(repo.ItemId, _tenant)).Should().BeTrue();
        (await Repository().LockDeployTargetAsync(repo.ItemId, _tenant)).Should().BeTrue("locking again is fine");

        (await Stored(repo)).Should().Match<Repo>(r => r.DeployTargetLocked && r.DeployTarget == "blob");
        (await Stored(other)).DeployTargetLocked.Should().BeFalse();
        (await Repository().LockDeployTargetAsync("unknown", _tenant)).Should().BeFalse();
    }

    [Fact]
    public async Task DeletingTheDeploymentUnlocksTheChoiceAndKeepsItsValue()
    {
        var repo = await StoreStaticSite(locked: true);

        (await Repository().ClearDeployedNamespace(repo.ItemId, _tenant, EventStatus.DELETED)).Should().BeTrue();

        (await Stored(repo)).Should().Match<Repo>(r =>
            !r.DeployTargetLocked && r.DeployTarget == "blob" && r.DeployedBlobContainer == "site-1" && r.DeployedNamespace == null);
    }

    [Fact]
    public async Task CallerWithoutEditRightsChangesNothing()
    {
        var repo = await StoreStaticSite(locked: false);
        var denied = new Mock<IReleaseDataAccess>();
        denied.Setup(a => a.EditFilterAsync(It.IsAny<string>(), It.IsAny<FilterDefinition<Repo>>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((FilterDefinition<Repo>?)null);

        (await Repository(denied.Object).LockDeployTargetAsync(repo.ItemId, _tenant)).Should().BeFalse();

        (await Stored(repo)).DeployTargetLocked.Should().BeFalse();
    }

    /// <summary>
    /// The repository page reads only the fields listed in SchemaDefinitions, through the real Genesis resolver. The new
    /// fields must be added there in every environment, or a static site is shown as a container.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepositoryPageSeesTheChoiceOnlyWhenItsFieldsAreListed(bool listed)
    {
        var repo = await StoreStaticSite(locked: true);
        string[] names = listed
            ? [nameof(Repo.RepoName), nameof(Repo.DeployTarget), nameof(Repo.DeployTargetLocked), nameof(Repo.DeployedBlobContainer)]
            : [nameof(Repo.RepoName)];
        await _fixture.Collection<SchemaDefinition>(SchemaCollection).InsertOneAsync(new SchemaDefinition
        {
            ItemId = Guid.NewGuid().ToString("N"), SchemaName = ReleaseSchemas.Repo, CollectionName = "Repos", IsSystemEntity = true,
            Fields = [.. names.Select(name => new FieldDefinition
            {
                Name = name, Type = name == nameof(Repo.DeployTargetLocked) ? "Boolean" : "String",
            })],
        });
        BlocksContext.SetContext(BlocksContext.Create(_tenant, ["role"], "user-1", true, "uri", "org",
            DateTime.UtcNow.AddHours(1), "e@x.com", ["perm"], "octo", "phone", "display", "oauth", _tenant));
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton(_fixture.DbContextProvider).AddBlocksDataAccess().BuildServiceProvider();
        var sut = Repository(new ReleaseDataAccess(services.GetRequiredService<IDataAccessResolver>(), NullLogger<ReleaseDataAccess>.Instance));

        var seen = await sut.GetRepoForView(repo.ItemId);
        var forDeploy = await sut.GetRepo(repo.ItemId);

        seen!.RepoName.Should().Be(repo.RepoName);
        seen.DeployTarget.Should().Be(listed ? "blob" : null);
        seen.DeployTargetLocked.Should().Be(listed);
        forDeploy!.DeployTarget.Should().Be("blob", "a deploy reads the whole repository, so it always uses the stored choice");
    }
}
