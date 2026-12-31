using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Shared.Utilities;
using Microsoft.Extensions.Configuration;

namespace Devops.DomainService.Deployment.Services;

/// <summary>What the UI needs to offer or show a repository's deploy target.</summary>
/// <param name="Target"><see cref="DeployTargets.Blob"/> or <see cref="DeployTargets.Container"/>.</param>
/// <param name="IsLocked">True once the user can no longer change it.</param>
/// <param name="StaticAvailable">Whether this installation can deploy static sites.</param>
public sealed record DeployTargetInfo(string Target, bool IsLocked, bool StaticAvailable);

/// <summary>The target a deploy uses, or the reason it must not start.</summary>
public sealed record DeployTargetDecision(string Target, bool IsLocked, bool IsChange, string? Refusal);

/// <summary>
/// The rules of the static site / container choice. The user makes it once per repository and environment; it is
/// locked by the first successful deployment.
/// </summary>
public static class DeployTargets
{
    /// <summary>A static site, served from blob storage.</summary>
    public const string Blob = "blob";

    /// <summary>A container in its own namespace. The default, and what every repository without a choice uses.</summary>
    public const string Container = "k8s";

    /// <summary>Setting that turns static sites on. Only where the Tekton pipeline has the release-static-publish task.</summary>
    public const string EnabledSetting = "BlobDeployEnabled";

    public const string UnknownMessage = "Choose Static site or Container as the deployment target.";
    public const string LockedMessage = "The deployment target can't be changed after the first successful deployment.";
    public const string UnavailableMessage = "Static sites are not available here yet.";
    public const string RunningMessage = "A deployment is still running. Change the deployment target when it has finished.";

    public static bool IsBlob(string? target) => string.Equals(target, Blob, StringComparison.OrdinalIgnoreCase);

    /// <summary>The stored choice. A repository without one deploys as a container.</summary>
    public static string Stored(Repo repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return IsBlob(repo.DeployTarget) ? Blob : Container;
    }

    /// <summary>
    /// Locked by a successful deployment. A repository deployed before the choice existed has no target stored and
    /// counts as locked too, unless its deployment was deleted.
    /// </summary>
    public static bool IsLocked(Repo repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return repo.DeployTargetLocked
            || (string.IsNullOrWhiteSpace(repo.DeployTarget)
                && repo.LastDeploymentDate is not null
                && !string.Equals(repo.LastDeploymentStatus, EventStatus.DELETED, StringComparison.OrdinalIgnoreCase));
    }

    public static DeployTargetInfo Describe(Repo repo, IConfiguration configuration) =>
        new(Stored(repo), IsLocked(repo), IsAvailable(configuration));

    /// <summary>Decides the target of a deploy. <paramref name="requested"/> blank keeps the stored one, as a push does.</summary>
    public static DeployTargetDecision Decide(Repo repo, string? requested, IConfiguration configuration)
    {
        var stored = Stored(repo);
        var locked = IsLocked(repo);
        var target = stored;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (IsBlob(requested.Trim()))
                target = Blob;
            else if (string.Equals(requested.Trim(), Container, StringComparison.OrdinalIgnoreCase))
                target = Container;
            else
                return new(stored, locked, false, UnknownMessage);
        }

        var change = target != stored;
        if (change && locked)
            return new(stored, locked, change, LockedMessage);
        // Never falls back to a container: that would change the user's choice without telling them.
        if (target == Blob && !IsAvailable(configuration))
            return new(target, locked, change, UnavailableMessage);
        return new(target, locked, change, null);
    }

    /// <summary>The repository's own storage container. It never changes, whatever happens to the domains.</summary>
    public static string BlobContainerOf(Repo repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
#pragma warning disable CA1308 // Azure container names must be lowercase.
        return (repo.ItemId ?? string.Empty).Trim().ToLowerInvariant();
#pragma warning restore CA1308
    }

    private static bool IsAvailable(IConfiguration configuration) =>
        bool.TryParse(configuration[EnabledSetting], out var enabled) && enabled;
}
