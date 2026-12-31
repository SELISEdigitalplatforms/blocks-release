using Blocks.Genesis.Entities.Release;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Shared.Models;

namespace Devops.DomainService.Deployment.Interfaces;

public interface IRepoRepository
{
    public Task<Repo> GetRepo(string repoId);
    public Task<Repo> GetRepo(string repoId, string tenantId);
    /// <summary>The repo as the caller may see it: properties a View column rule hides are cleared. Never save it back.</summary>
    public Task<Repo?> GetRepoForView(string repoId);
    public Task<Repo?> GetRepoByBranch(string tenantId, string repoName, string branch);
    public Task<List<Repo>?> GetRepos();
    public Task<List<Build>?> GetRepoBuildList(
        string RepoId,
        string? branch,
        int pageNumber,
        int pageSize);

    /// <summary>
    /// How many builds <see cref="GetRepoBuildList"/> pages over for the same repository and
    /// branch. A paged client cannot know how many pages exist without it.
    /// </summary>
    public Task<long> GetRepoBuildCount(string RepoId, string? branch);
    public Task SaveRepo(Repo repo);
    public Task<bool> UpdateRepo(RepoUpdateRequest repo);
    public Task<bool> UpdateRepo(RepoUpdateRequest repo,string tenantId);
    public Task<bool> UpdateRepo(Repo repo);
    public Task<bool> UpdateRepo(Repo repo, string tenantId);
    /// <summary>Checks the repo against the Repo schema's validation rules before anything is written; throws when one is refused.</summary>
    public Task CheckRepoAsync(Repo repo, string tenantId);
    public Task<bool> ClearDeployedNamespace(string repoId, string tenantId, string lastDeploymentStatus);
    public Task<bool> ClearDeployedNamespace(string repoId, Tenant project, string lastDeploymentStatus);
    public Task<List<Repo>> GetProjectRepos(string tenantId, string? resourceId = null);
    public Task<List<Repo>> GetProjectRepos(Tenant project, string? resourceId = null);
    public Task<bool> ArchiveRepo(string repoId, string tenantId);
    public Task<bool> ArchiveRepo(string repoId, Tenant project);
    public Task<IReadOnlyList<RepoWithBuildsResponse>> GetReposWithBuildsAsync(string projectId);
    public Task<DeploySettings> GetDeploySettings(string hostingProviderId, string regionId, string machineConfigId);
    /// <summary>Whether the edit policy lets the caller change this repository at all (false: denied).</summary>
    public Task<bool> CanEditRepoAsync(string repoId);
    /// <summary>
    /// Checks one custom domain (stored form) against CustomDeploymentUrl's validation rules before anything is
    /// written; throws <see cref="Blocks.Genesis.DataAccess.Rules.DataValidationException"/> when a rule refuses it.
    /// </summary>
    public Task CheckRepoCustomDomainAsync(string customDeploymentUrl);
    /// <summary>
    /// Sets the repository's custom domains: the list, its first entry as CustomDeploymentUrl (null when empty) and,
    /// when the list is empty, IsCustomDomainOnly false. Matches ItemId, the caller's project, not archived and the
    /// edit policy; MatchedCount 0 means nothing was written.
    /// </summary>
    public Task<BulkOperationSummary> UpdateRepoCustomDomainsAsync(string repoId, IReadOnlyList<string> customDeploymentUrls);
    /// <summary>
    /// One query on the root RepoCustomDomains reservations: every row of <paramref name="repoIds"/> in
    /// <paramref name="projectId"/>, plus every row in any project whose stored domain is one of <paramref name="hosts"/>
    /// in any stored form.
    /// </summary>
    public Task<List<RepoCustomDomain>> FindRepoCustomDomainsAsync(string projectId, IReadOnlyCollection<string> repoIds, IReadOnlyCollection<string> hosts);
    /// <summary>The reservation rows of <paramref name="projectId"/> whose stored domain is <paramref name="host"/> in any stored form.</summary>
    public Task<List<RepoCustomDomain>> FindRepoCustomDomainsByHostAsync(string projectId, string host);
    /// <summary>The project's domain reservations (one per repository and host): the custom domains its repositories use.</summary>
    public Task<long> CountRepoCustomDomainsAsync(string projectId);
    public Task InsertRepoCustomDomainsAsync(IReadOnlyCollection<RepoCustomDomain> rows);
    public Task DeleteRepoCustomDomainsAsync(IReadOnlyCollection<string> itemIds);
    public Task<List<string>> GetProjectPeopleList(string tenantId);
    public Task<bool> UpdateRepoDependencyTrackProjectUuid(string repoId, string dependencyTrackProjectUuid, string tenantId);
    public Task<bool> UpdateRepoSecretStoreItemId(string repoId, string secretStoreItemId, string tenantId);
    public Task<bool> UpdateRepoGithubWebhookActive(string repoId, bool active);
    /// <summary>Locks the repository's deploy target after a successful deployment. True when the repository was found.</summary>
    public Task<bool> LockDeployTargetAsync(string repoId, string tenantId);



}
