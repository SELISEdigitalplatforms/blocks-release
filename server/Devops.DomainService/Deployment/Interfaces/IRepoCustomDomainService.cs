using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Shared.Entities;

namespace Devops.DomainService.Deployment.Interfaces;

/// <summary>A repository's custom domains: checking and saving them (<c>repo-update</c>) and who uses a domain.</summary>
public interface IRepoCustomDomainService
{
    /// <summary>
    /// Checks every requested domain and, only when all pass, reserves the new hosts, updates each repository and
    /// frees the hosts it dropped. A refusal answers 400 "Custom domains not saved." with errors keyed by host.
    /// </summary>
    Task<BaseApiResponse> UpdateAsync(RepoDomainUpdateRequest request);

    /// <summary>
    /// The first non-archived repository of <paramref name="projectId"/> that holds <paramref name="host"/> (already
    /// normalized), found through its reservation rows. Reads only that project's repositories. Throws on a
    /// database error.
    /// </summary>
    Task<RepoCustomDomainUsage> GetUsageAsync(string projectId, string host);
}
