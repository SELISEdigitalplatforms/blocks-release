namespace Devops.DomainService.Deployment.Models;

/// <summary>Whether a repository uses a custom domain, and which one.</summary>
public sealed record RepoCustomDomainUsage(bool InUse, string? RepoId, string? RepoName)
{
    public static readonly RepoCustomDomainUsage NotInUse = new(false, null, null);
}
