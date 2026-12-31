using System.Text.Json;
using Blocks.Genesis;
using Blocks.Genesis.Entities.Release;
using IngestStatus = Billing.Core.Usage.IngestStatus;
using BillingDriver;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Shared.Utilities;

namespace Worker.BuildUsage;

/// <summary>
/// Reports a finished build's minutes to billing in-process (<see cref="IBillingDriverService"/>), on the database of
/// the root tenant. One usage event per build:
/// <list type="bullet">
/// <item>event id: the build id, so a retry is a duplicate, not new usage;</item>
/// <item>code: <see cref="EventCode"/>, the event code of billing's <c>build-minutes</c> meter (SUM of <see cref="MinutesProperty"/>);</item>
/// <item>subject: <c>ext:&lt;tenantGroupId&gt;</c>, the OS project (omitted when the tenant has no group; billing then attributes by
/// scope or keeps the event unattributed);</item>
/// <item>scope: the environment tenant id;</item>
/// <item>timestamp: when the deployment was decided.</item>
/// </list>
/// A build that succeeded also reports one <see cref="DeployedEventCode"/> event (its deployment, billing's <c>deployments</c> meter).
/// Billing's refs are lowercase (<c>[a-z0-9][a-z0-9-]{0,62}</c>), so the tenant and group ids are sent in lowercase.
/// Never throws: a billing problem is logged as a warning and the build goes on.
/// </summary>
public sealed class BillingBuildUsageReporter(
    IBillingDriverService billing,
    ITenants tenants,
    IConfiguration configuration,
    ILogger<BillingBuildUsageReporter> logger) : IBuildUsageReporter
{
    /// <summary>The event code billing's <c>build-minutes</c> meter counts (catalog: <c>eventCode</c>).</summary>
    public const string EventCode = "build.finished";

    /// <summary>The property the meter sums (catalog: <c>aggregationKey</c>).</summary>
    public const string MinutesProperty = "minutes";

    /// <summary>The event code billing's <c>deployments</c> meter counts (catalog: <c>eventCode</c>, COUNT).</summary>
    public const string DeployedEventCode = "release.deployed";

    /// <summary>Recorded as the event's source.</summary>
    public const string Source = "blocks-release";

    /// <summary>Recorded as the caller in billing's audit entries.</summary>
    public const string Actor = "system:blocks-release";

    public async Task BuildFinishedAsync(Build build, string tenantId, string outcome, DateTimeOffset finishedAt, CancellationToken ct = default)
    {
        try
        {
            if (build is null || string.IsNullOrWhiteSpace(build.ItemId) || string.IsNullOrWhiteSpace(tenantId))
            {
                logger.LogWarning("Build usage not reported: no build id or tenant. build={BuildId} tenant={TenantId}", build?.ItemId, tenantId);
                return;
            }

            var tenantGroupId = ResolveTenantGroupId(tenantId);
            // Apart from the minutes, so that a problem with one never loses the other.
            if (outcome == EventStatus.SUCCEEDED)
                await SendAsync(CreateDeployedEvent(build, tenantId, finishedAt, tenantGroupId), build, tenantId, ct);

            var usageEvent = CreateEvent(build, tenantId, outcome, finishedAt, tenantGroupId);
            if (usageEvent is null)
            {
                logger.LogWarning("Build usage not reported: the build has no start time. build={BuildId} tenant={TenantId}", build.ItemId, tenantId);
                return;
            }

            await SendAsync(usageEvent, build, tenantId, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Build usage report failed. build={BuildId} tenant={TenantId} status={ErrorType}", build?.ItemId, tenantId, ex.GetType().Name);
        }
    }

    private async Task SendAsync(UsageEventInput usageEvent, Build build, string tenantId, CancellationToken ct)
    {
        try
        {
            var workspace = configuration["Billing:Workspace"];
            var context = new BillingCallContext(string.IsNullOrWhiteSpace(workspace) ? "live" : workspace, Actor: Actor);
            var response = await billing.Usage.IngestAsync(context, new UsageIngestRequest([usageEvent]), ct);

            if (!response.IsSuccess)
            {
                logger.LogWarning("Build usage refused by billing. build={BuildId} tenant={TenantId} status={StatusCode} error={Error} message={Message}",
                    build.ItemId, tenantId, (int)response.StatusCode, response.Error, response.Message);
                return;
            }

            var result = response.Data?.Results is { Count: > 0 } results ? results[0] : null;
            if (result is { Status: IngestStatus.Rejected or IngestStatus.Unattributed })
                logger.LogWarning("Build usage {Status} by billing. build={BuildId} tenant={TenantId} subject={Subject} reason={Reason}",
                    result.Status, build.ItemId, tenantId, usageEvent.Subject, result.Reason);
            else
                logger.LogInformation("Build usage reported. build={BuildId} tenant={TenantId} event={Event} status={Status}",
                    build.ItemId, tenantId, usageEvent.Code, result?.Status);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Build usage report failed. build={BuildId} tenant={TenantId} event={Event} status={ErrorType}",
                build.ItemId, tenantId, usageEvent.Code, ex.GetType().Name);
        }
    }

    /// <summary>The deployment of a build that succeeded: one event per build, whose id makes a retry a duplicate.</summary>
    public static UsageEventInput CreateDeployedEvent(Build build, string tenantId, DateTimeOffset finishedAt, string? tenantGroupId)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new UsageEventInput(
            EventId: $"{build.ItemId}-deployed",
            Code: DeployedEventCode,
            Subject: SubjectOf(tenantGroupId),
            Scope: tenantId.Trim().ToLowerInvariant(),
            Timestamp: finishedAt,
            Source: Source);
    }

    private static string? SubjectOf(string? tenantGroupId) =>
        string.IsNullOrWhiteSpace(tenantGroupId) ? null : $"ext:{tenantGroupId.Trim().ToLowerInvariant()}";

    /// <summary>
    /// The build's usage event, or null when the build has no start time. <paramref name="tenantGroupId"/> null or empty sends no
    /// subject (scope only).
    /// </summary>
    public static UsageEventInput? CreateEvent(Build build, string tenantId, string outcome, DateTimeOffset finishedAt, string? tenantGroupId)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (StartedAt(build) is not { } startedAt) return null;

        var properties = new Dictionary<string, JsonElement>
        {
            [MinutesProperty] = JsonSerializer.SerializeToElement(Minutes(startedAt, finishedAt)),
            ["outcome"] = JsonSerializer.SerializeToElement(outcome == EventStatus.SUCCEEDED ? "succeeded" : "failed"),
        };
        return new UsageEventInput(
            EventId: build.ItemId,
            Code: EventCode,
            Subject: SubjectOf(tenantGroupId),
            Scope: tenantId.Trim().ToLowerInvariant(),
            Timestamp: finishedAt,
            Properties: properties,
            Source: Source);
    }

    /// <summary>
    /// When the build started: its <see cref="Build.CreatedDate"/> (saved when the PipelineRun is created), else its earliest
    /// event. Stored dates are UTC.
    /// </summary>
    public static DateTimeOffset? StartedAt(Build build)
    {
        ArgumentNullException.ThrowIfNull(build);
        if (build.CreatedDate != default) return AsUtc(build.CreatedDate);
        var first = build.Events?.Where(e => e is not null && e.CreatedAt != default).Select(e => e.CreatedAt).DefaultIfEmpty().Min() ?? default;
        return first == default ? null : AsUtc(first);
    }

    /// <summary>Whole minutes, rounded up (a 61-second build is 2 minutes); never negative.</summary>
    public static decimal Minutes(DateTimeOffset startedAt, DateTimeOffset finishedAt)
    {
        var elapsed = finishedAt - startedAt;
        return elapsed <= TimeSpan.Zero ? 0m : (decimal)Math.Ceiling(elapsed.TotalMinutes);
    }

    private string? ResolveTenantGroupId(string tenantId)
    {
        try { return tenants.GetTenantByID(tenantId)?.TenantGroupId; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tenant group not resolved for build usage; reporting by scope only. tenant={TenantId}", tenantId);
            return null;
        }
    }

    private static DateTimeOffset AsUtc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());
}
