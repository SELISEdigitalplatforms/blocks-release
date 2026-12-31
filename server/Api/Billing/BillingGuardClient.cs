using BillingDriver;
using Blocks.Extensions.DependencyInjection;
using Devops.DomainService.Billing;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Api.Billing;

/// <summary>
/// <see cref="IBillingGuardClient"/> over billing's in-process driver (<see cref="IBillingDriverService.Guard"/>), registered by
/// <see cref="ApiBillingRegistration.AddReleaseBilling"/> only when <c>Billing:Enabled</c> is true. Fails open: no driver, a
/// refusal of the call itself (not a denial), an exception or no answer within <see cref="Timeout"/> proceed with one warning
/// (operation, tenant group, reason; nothing secret). The driver is scoped, so it is resolved per call from a new scope.
/// </summary>
public sealed class BillingGuardClient(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<BillingGuardClient> logger)
    : IBillingGuardClient
{
    /// <summary>The longest Release waits for billing before it goes on without an answer.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Recorded as the caller in billing's audit entries.</summary>
    public const string Actor = "system:blocks-release";

    /// <summary>Replaceable in tests.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    public bool IsConfigured => true;

    public async Task<GuardOutcome> CheckAsync(
        string tenantGroupId,
        string operation,
        decimal quantity = 1,
        decimal? current = null,
        string? scopeId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tenantGroupId))
        {
            logger.LogWarning("Billing guard skipped: no tenant group. operation={Operation}", operation);
            return GuardOutcome.Proceed;
        }

        var group = tenantGroupId.Trim().ToLowerInvariant();
        try
        {
            using var scope = scopes.CreateScope();
            var billing = scope.ServiceProvider.GetService<IBillingDriverService>();
            if (billing is null)
            {
                logger.LogWarning("Billing guard skipped: billing is not registered. operation={Operation} tenantGroup={TenantGroup}", operation, group);
                return GuardOutcome.Proceed;
            }

            var workspace = configuration["Billing:Workspace"];
            var context = new BillingCallContext(string.IsNullOrWhiteSpace(workspace) ? "live" : workspace, Actor: Actor);
            var request = new GuardCheck("ext:" + group, operation, quantity, current, scopeId?.Trim().ToLowerInvariant());

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var response = await billing.Guard.CheckAsync(context, request, timeout.Token).WaitAsync(Timeout, ct).ConfigureAwait(false);

            if (response is null || !response.IsSuccess || response.Data is null)
            {
                logger.LogWarning(
                    "Billing guard proceeds: billing did not answer. operation={Operation} tenantGroup={TenantGroup} status={StatusCode} error={Error}",
                    operation, group, (int?)response?.StatusCode, response?.Error);
                return GuardOutcome.Proceed;
            }

            var decision = response.Data;
            if (decision.Allowed)
                return GuardOutcome.Proceed;

            logger.LogInformation(
                "Billing denied the operation. operation={Operation} tenantGroup={TenantGroup} reason={Reason} limit={Limit} used={Used} requested={Requested}",
                operation, group, decision.Reason, decision.Limit, decision.Used, decision.Requested);
            return GuardOutcome.Deny(ToRefusal(decision, operation));
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Billing guard proceeds: no answer within {Timeout}. operation={Operation} tenantGroup={TenantGroup}", Timeout, operation, group);
            return GuardOutcome.Proceed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Billing guard proceeds: the check failed. operation={Operation} tenantGroup={TenantGroup} errorType={ErrorType}",
                operation, group, ex.GetType().Name);
            return GuardOutcome.Proceed;
        }
    }

    /// <summary>The <c>billing</c> object of the refusal, from billing's decision.</summary>
    public static BillingRefusal ToRefusal(GuardDecision decision, string operation)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return new BillingRefusal
        {
            Reason = decision.Reason,
            Operation = string.IsNullOrWhiteSpace(decision.Operation) ? operation : decision.Operation,
            Feature = decision.Feature,
            Limit = decision.Limit,
            Used = decision.Used,
            Requested = decision.Requested,
            Plan = decision.Plan,
            UpgradeHint = decision.UpgradeHint,
            Message = string.IsNullOrWhiteSpace(decision.Message) ? BillingRefusal.DefaultMessage : decision.Message
        };
    }
}

/// <summary>
/// Billing in-process for the Release Api (the builds, deploys and custom domains it accepts are checked there), as the
/// Worker already registers it for build usage: on the root tenant's database, when <c>Billing:Enabled</c> is true. Without that setting nothing of
/// billing is registered and every check proceeds.
/// </summary>
public static class ApiBillingRegistration
{
    /// <summary>The switch of billing in this host, in its settings document (<c>KeyValueStores</c>); off unless it is true.</summary>
    public const string EnabledKey = "Billing:Enabled";

    public static bool IsConfigured(IConfiguration? configuration) => bool.TryParse(configuration?[EnabledKey], out var enabled) && enabled;

    /// <summary>Call after Genesis's and the domain's registrations (billing needs Genesis's IDbContextProvider).</summary>
    public static IServiceCollection AddReleaseBilling(this IServiceCollection services, IConfiguration configuration)
    {
        if (!IsConfigured(configuration))
            return services;

        // Registrations only: completes synchronously.
        services.RegisterBlocksBillingServicesAsync(configuration).GetAwaiter().GetResult();
        services.Replace(ServiceDescriptor.Singleton<IBillingGuardClient, BillingGuardClient>());
        return services;
    }

    /// <summary>Billing's start-up, once after the host is built. A failure is logged and the Api still serves (checks fail open).</summary>
    public static async Task StartReleaseBillingAsync(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Api.Billing");
        if (!IsConfigured(services.GetService<IConfiguration>()))
        {
            logger.LogInformation("{Key} is not true: billing is not registered and billing checks always proceed.", EnabledKey);
            return;
        }
        try
        {
            await services.StartBlocksBillingAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Billing start-up failed: billing checks proceed (fail open) until it is fixed.");
        }
    }
}
