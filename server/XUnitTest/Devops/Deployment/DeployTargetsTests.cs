using Blocks.Genesis;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Utilities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Moq;
using System.Net;
using Xunit;

namespace XUnitTest.Devops.Deployment;

/// <summary>The static site / container choice: its rules, and what a deploy does with them.</summary>
public sealed class DeployTargetsTests : IDisposable
{
    private const string Tenant = "tenant-1";
    private readonly DeploymentServiceFactory _f = new();
    private Repo? _saved;

    public void Dispose() => BlocksContext.ClearContext();

    private static IConfiguration Config(bool enabled = true) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [DeployTargets.EnabledSetting] = enabled ? "true" : null,
        }).Build();

    private static Repo NewRepo(string? target = null, bool locked = false, DateTime? deployed = null, string? status = null) => new()
    {
        ItemId = "Repo-1", ProjectId = Tenant, ProjectName = "Demo", RepoName = "web", RepoUrl = "https://github.com/org/web",
        Branch = "dev", DefaultDeploymentUrl = "https://web.example.com", CreatedBy = "user-1",
        DeployTarget = target, DeployTargetLocked = locked, LastDeploymentDate = deployed, LastDeploymentStatus = status!,
    };

    [Theory]
    [InlineData(null, null, "k8s")]
    [InlineData(null, "blob", "blob")]
    [InlineData(null, " BLOB ", "blob")]
    [InlineData("blob", null, "blob")]
    [InlineData("blob", "k8s", "k8s")]
    public void UnlockedChoiceIsTheRequestedOneElseTheStoredOne(string? stored, string? requested, string expected)
    {
        var decision = DeployTargets.Decide(NewRepo(stored), requested, Config());

        decision.Refusal.Should().BeNull();
        decision.Target.Should().Be(expected);
    }

    [Fact]
    public void LockedChoiceRefusesAnotherTargetAndAcceptsItsOwn()
    {
        var repo = NewRepo("blob", locked: true);

        DeployTargets.Decide(repo, "k8s", Config()).Refusal.Should().Be(DeployTargets.LockedMessage);
        DeployTargets.Decide(repo, "blob", Config()).Refusal.Should().BeNull();
        DeployTargets.Decide(repo, null, Config()).Target.Should().Be("blob");
    }

    [Fact]
    public void RepositoryDeployedBeforeTheChoiceIsALockedContainerUntilDeleted()
    {
        var deployed = NewRepo(deployed: DateTime.UtcNow, status: EventStatus.SUCCEEDED);
        DeployTargets.Decide(deployed, "blob", Config()).Refusal.Should().Be(DeployTargets.LockedMessage);
        DeployTargets.Describe(deployed, Config()).Should().Be(new DeployTargetInfo("k8s", true, true));

        var deleted = NewRepo(deployed: DateTime.UtcNow, status: EventStatus.DELETED);
        DeployTargets.Decide(deleted, "blob", Config()).Refusal.Should().BeNull();
    }

    [Theory]
    [InlineData("blob", null)]
    [InlineData(null, "blob")]
    public void StaticSiteIsRefusedNotTurnedIntoAContainerWhereItIsOff(string? stored, string? requested) =>
        DeployTargets.Decide(NewRepo(stored), requested, Config(enabled: false)).Refusal.Should().Be(DeployTargets.UnavailableMessage);

    [Fact]
    public void UnknownTargetIsRefused() =>
        DeployTargets.Decide(NewRepo(), "vm", Config()).Refusal.Should().Be(DeployTargets.UnknownMessage);

    [Fact]
    public void SettingsRequestCannotCarryTheChoice() =>
        typeof(RepoUpdateRequest).GetProperties().Should().NotContain(p => p.Name.StartsWith("DeployTarget", StringComparison.Ordinal));

    private async Task<(bool Ok, string Message)> Deploy(Repo repo, string? target)
    {
        BlocksContext.SetContext(BlocksContext.Create(Tenant, ["role"], "user-1", true, "uri", "org",
            DateTime.UtcNow.AddHours(1), "e@x.com", ["perm"], "octo", "phone", "display", "oauth", Tenant));
        _f.Config[DeployTargets.EnabledSetting] = "true";
        _f.TokenRepo.Setup(t => t.getToken("user-1")).ReturnsAsync("gh-token");
        _f.Vcs.Setup(v => v.GetRepoBranchByName("web", "dev")).ReturnsAsync((true, string.Empty));
        _f.RepoRepo.Setup(r => r.GetRepo("Repo-1")).ReturnsAsync(repo);
        _f.RepoRepo.Setup(r => r.UpdateRepo(It.IsAny<Repo>(), Tenant)).Callback<Repo, string>((r, _) => _saved = r).ReturnsAsync(true);
        _f.CustomObjects.Setup(c => c.CreateNamespacedCustomObjectWithHttpMessagesAsync(
                It.IsAny<object>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new k8s.Autorest.HttpOperationResponse<object> { Body = new Dictionary<string, object>() });

        var result = await _f.BuildService().RunBuild(new RepoBuildRequest { RepoId = "Repo-1", DeployTarget = target });
        return (result.IsSuccess, result.Message);
    }

    /// <summary>One build whose stored status is not final; <paramref name="tektonStatus"/> is what Tekton says about its run.</summary>
    private void UnfinishedBuild(string tektonStatus)
    {
        _f.BuildRepo.Setup(b => b.GetBuilds("Repo-1", Tenant)).ReturnsAsync(
            [new Build { PipelineRunName = "run-1", Status = "Running" }, new Build { PipelineRunName = "run-0", Status = EventStatus.SUCCEEDED }]);
        _f.CustomObjects.Setup(c => c.GetNamespacedCustomObjectWithHttpMessagesAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "run-1",
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new k8s.Autorest.HttpOperationResponse<object>
            {
                Body = new { status = new { conditions = new[] { new { status = tektonStatus } } } },
            });
    }

    [Fact]
    public async Task DeploySavesTheChoiceItsContainerAndTheBuildSnapshot()
    {
        var (ok, message) = await Deploy(NewRepo(), "blob");

        ok.Should().BeTrue(message);
        _saved!.DeployTarget.Should().Be("blob");
        _saved.DeployTargetLocked.Should().BeFalse();
        _saved.DeployedBlobContainer.Should().Be("repo-1");
        _f.BuildRepo.Verify(b => b.SaveBuild(It.Is<Build>(build => build.DeployTarget == "blob"), Tenant), Times.Once);
    }

    [Fact]
    public async Task DeployOfAnOlderRepositoryKeepsItLocked()
    {
        var (ok, message) = await Deploy(NewRepo(deployed: DateTime.UtcNow, status: EventStatus.SUCCEEDED), null);

        ok.Should().BeTrue(message);
        _saved!.DeployTarget.Should().Be("k8s");
        _saved.DeployTargetLocked.Should().BeTrue();
        _saved.DeployedBlobContainer.Should().BeNull();
    }

    [Fact]
    public async Task ContainerAfterAFailedStaticSiteKeepsTheRecordOfItsFiles()
    {
        var repo = NewRepo("blob");
        repo.DeployedBlobContainer = "repo-1";

        (await Deploy(repo, "k8s")).Ok.Should().BeTrue();

        _saved!.DeployTarget.Should().Be("k8s");
        _saved.DeployedBlobContainer.Should().Be("repo-1");
    }

    [Fact]
    public async Task RefusedChoiceStartsAndSavesNothing()
    {
        var (ok, message) = await Deploy(NewRepo("k8s", locked: true), "blob");

        ok.Should().BeFalse();
        message.Should().Be(DeployTargets.LockedMessage);
        _saved.Should().BeNull();
        _f.CustomObjects.Invocations.Should().BeEmpty();
        _f.Webhook.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task ChoiceCannotChangeWhileADeployRuns()
    {
        UnfinishedBuild("Unknown");
        var repo = NewRepo("k8s");

        var (ok, message) = await Deploy(repo, "blob");

        ok.Should().BeFalse();
        message.Should().Be(DeployTargets.RunningMessage);
        repo.DeployTarget.Should().Be("k8s");
        _saved.Should().BeNull();
        _f.CustomObjects.Invocations.Should().ContainSingle("only the unfinished run is looked up, and nothing is started");
    }

    [Fact]
    public async Task BuildWithoutAFinalStatusDoesNotBlockTheChoiceOnceItsRunHasEnded()
    {
        UnfinishedBuild("False");

        var (ok, message) = await Deploy(NewRepo("k8s"), "blob");

        ok.Should().BeTrue(message);
        _saved!.DeployTarget.Should().Be("blob");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("blob")]
    public async Task UnchangedChoiceDoesNotLookUpBuilds(string? requested)
    {
        (await Deploy(NewRepo("blob"), requested)).Ok.Should().BeTrue();

        _f.BuildRepo.Verify(b => b.GetBuilds(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
