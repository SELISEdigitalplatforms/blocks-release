using System.Text.Json.Serialization;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;

namespace Devops.DomainService.Billing;

/// <summary>
/// The operations Release asks billing about before it does them (lower case, <c>&lt;service&gt;.&lt;thing&gt;.&lt;action&gt;</c>).
/// Release holds no plan logic: billing's operation rules decide, and an operation without a rule is allowed.
/// </summary>
public static class BillingOperations
{
    /// <summary>A build (a Tekton PipelineRun) of a repository is started.</summary>
    public const string BuildStart = "release.build.start";

    /// <summary>The build deploys the repository (every Release pipeline ends with the deploy step).</summary>
    public const string Deploy = "release.deploy";

    /// <summary>Custom domains added to repositories (quantity = the hosts new to their repositories).</summary>
    public const string CustomDomainAdd = "release.custom-domain.add";
}

/// <summary>
/// The <c>billing</c> object of a refusal, the same in every Blocks service:
/// <c>{ code: "billing_denied", reason, operation, feature, limit, used, requested, plan, upgradeHint }</c>.
/// </summary>
public sealed class BillingRefusal
{
    public const string DeniedCode = "billing_denied";

    public const string DefaultMessage = "This operation is not included in the project's plan.";

    public string Code { get; init; } = DeniedCode;
    public string? Reason { get; init; }
    public string? Operation { get; init; }
    public string? Feature { get; init; }

    /// <summary>The plan's limit; null means unlimited (or none applies).</summary>
    public decimal? Limit { get; init; }
    public decimal? Used { get; init; }
    public decimal? Requested { get; init; }
    public string? Plan { get; init; }
    public string? UpgradeHint { get; init; }

    /// <summary>Billing's user-facing English message; sent as <c>errors.billing</c> and <c>message</c>, not inside this object.</summary>
    [JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public string Message { get; init; } = DefaultMessage;
}

/// <summary>What a billing check tells the caller: go on, or refuse with <see cref="Refusal"/>.</summary>
public sealed record GuardOutcome(bool Allowed, BillingRefusal? Refusal)
{
    /// <summary>Go on: billing allowed it, has no rule for it, is not configured or could not answer (fail open).</summary>
    public static GuardOutcome Proceed { get; } = new(true, null);

    public static GuardOutcome Deny(BillingRefusal refusal) => new(false, refusal ?? throw new ArgumentNullException(nameof(refusal)));

    public bool IsDenied => !Allowed;
}

/// <summary>
/// Asks billing (in-process, <c>SeliseBlocks.BillingDriver.OS</c>) whether an operation may run. Never throws: billing not
/// registered, an error answer, an exception or no answer within 2 seconds all proceed and are logged once as a warning.
/// The default (<see cref="NoOpBillingGuardClient"/>) always proceeds; the Api replaces it with the driver-backed client when
/// <c>Billing:Enabled</c> is true (kept out of this assembly, which SeliseBlocks.ReleaseDriver.OS bundles).
/// </summary>
public interface IBillingGuardClient
{
    /// <summary>False when billing is not configured: every check proceeds without asking.</summary>
    bool IsConfigured { get; }

    /// <param name="tenantGroupId">The project (tenant group) id; billing's subject is <c>ext:&lt;id lower case&gt;</c>.</param>
    /// <param name="operation">See <see cref="BillingOperations"/>.</param>
    /// <param name="quantity">How many the caller is about to add or start.</param>
    /// <param name="current">How many the project holds now, when only the caller knows it.</param>
    /// <param name="scopeId">The environment's tenant id (lower case), when the operation is about one environment.</param>
    Task<GuardOutcome> CheckAsync(
        string tenantGroupId,
        string operation,
        decimal quantity = 1,
        decimal? current = null,
        string? scopeId = null,
        CancellationToken ct = default);
}

/// <summary>Billing is not configured: every operation proceeds.</summary>
public sealed class NoOpBillingGuardClient : IBillingGuardClient
{
    public bool IsConfigured => false;

    public Task<GuardOutcome> CheckAsync(
        string tenantGroupId, string operation, decimal quantity = 1, decimal? current = null, string? scopeId = null,
        CancellationToken ct = default) =>
        Task.FromResult(GuardOutcome.Proceed);
}

/// <summary>
/// Release's billing checks for an environment tenant (a repository's project): finds the project (the tenant's group) the
/// operation is billed to and asks <see cref="IBillingGuardClient"/>. Never throws; anything it cannot work out proceeds
/// (fail open). The root tenant (the platform's own project) is not billed: its checks always proceed.
/// </summary>
public interface IReleaseBillingGuard
{
    Task<GuardOutcome> CheckAsync(string? tenantId, string operation, decimal quantity = 1, decimal? current = null, CancellationToken ct = default);
}

public sealed class ReleaseBillingGuard : IReleaseBillingGuard
{
    private readonly IBillingGuardClient _client;
    private readonly ITenants _tenants;
    private readonly ILogger<ReleaseBillingGuard> _logger;

    public ReleaseBillingGuard(IBillingGuardClient client, ITenants tenants, ILogger<ReleaseBillingGuard> logger)
    {
        _client = client;
        _tenants = tenants;
        _logger = logger;
    }

    public async Task<GuardOutcome> CheckAsync(string? tenantId, string operation, decimal quantity = 1, decimal? current = null, CancellationToken ct = default)
    {
        if (!_client.IsConfigured)
            return GuardOutcome.Proceed;

        try
        {
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                _logger.LogWarning("Billing guard proceeds: no tenant. operation={Operation}", operation);
                return GuardOutcome.Proceed;
            }

            var tenant = _tenants.GetTenantByID(tenantId);
            if (tenant is null)
            {
                _logger.LogWarning("Billing guard proceeds: tenant not found. operation={Operation} tenant={TenantId}", operation, tenantId);
                return GuardOutcome.Proceed;
            }
            if (tenant.IsRootTenant)
                return GuardOutcome.Proceed;
            if (string.IsNullOrWhiteSpace(tenant.TenantGroupId))
            {
                _logger.LogWarning("Billing guard proceeds: the tenant has no project (tenant group). operation={Operation} tenant={TenantId}", operation, tenantId);
                return GuardOutcome.Proceed;
            }

            return await _client.CheckAsync(tenant.TenantGroupId, operation, quantity, current, tenantId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Billing guard proceeds: the check failed. operation={Operation} tenant={TenantId} errorType={ErrorType}",
                operation, tenantId, ex.GetType().Name);
            return GuardOutcome.Proceed;
        }
    }
}

/// <summary>Release's refusal envelope (<c>BaseApiResponse</c> family) for a billing denial: HTTP 403.</summary>
public static class BillingRefusals
{
    /// <summary>The key of the refusal's message in <c>errors</c>.</summary>
    public const string ErrorKey = "billing";

    public static Dictionary<string, string> Errors(BillingRefusal refusal) => new() { [ErrorKey] = refusal.Message };
}
