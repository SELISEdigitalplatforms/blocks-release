using Blocks.Genesis.Entities.Release;

namespace Devops.DomainService.Deployment.Interfaces;

/// <summary>
/// Reports a finished build's usage (its build minutes) to billing. Called once a build's deployment is decided (Succeeded or
/// Failed). The default (<see cref="NoOpBuildUsageReporter"/>) reports nothing; the Worker replaces it with one that calls
/// billing in-process. An implementation never throws: a billing problem must not fail the build pipeline.
/// </summary>
public interface IBuildUsageReporter
{
    /// <param name="build">The finished build (its id is the usage event id, so a retry is idempotent).</param>
    /// <param name="tenantId">The environment tenant the build ran for (the build's project id).</param>
    /// <param name="outcome">Succeeded or Failed.</param>
    /// <param name="finishedAt">When the deployment was decided.</param>
    Task BuildFinishedAsync(Build build, string tenantId, string outcome, DateTimeOffset finishedAt, CancellationToken ct = default);
}

/// <summary>Reports nothing: hosts without billing (the Api, OS through SeliseBlocks.ReleaseDriver.OS unless it registers its own).</summary>
public sealed class NoOpBuildUsageReporter : IBuildUsageReporter
{
    public Task BuildFinishedAsync(Build build, string tenantId, string outcome, DateTimeOffset finishedAt, CancellationToken ct = default) =>
        Task.CompletedTask;
}
