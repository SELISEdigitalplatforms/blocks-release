using System.Net;
using Blocks.Genesis;
using Blocks.Genesis.DataAccess.Rules;
using Devops.DomainService.Billing;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Shared.Utilities;
using Devops.DomainService.Validators;
using FluentValidation;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Devops.DomainService.Deployment.Services;

/// <inheritdoc cref="IRepoCustomDomainService"/>
/// <remarks>
/// Checks run in the spec's order and nothing is written until all pass: request shape, host format, repeats and
/// blocked hosts (the validator), then each repository, verified project domains, hosts used by another
/// repository and the Genesis data rules. Writes, per repository: reserve the new hosts, update the repository,
/// free the dropped hosts. Two saves claiming the same new host at the same instant can both pass (no unique
/// index, accepted by the spec).
/// </remarks>
public class RepoCustomDomainService : IRepoCustomDomainService
{
    public const string NotSavedMessage = "Custom domains not saved.";
    private const string FailedNotification = "release-custom-domain-failed";
    private const string RequestKey = RepoDomainUpdateValidator.RequestKey;

    private readonly IValidator<RepoDomainUpdateRequest> _validator;
    private readonly IRepoRepository _repos;
    private readonly ITenantLookupRepository _tenants;
    private readonly ILogger<RepoCustomDomainService> _logger;
    private readonly INotificationService? _notifications;
    private readonly IReleaseBillingGuard? _billingGuard;

    public RepoCustomDomainService(
        IValidator<RepoDomainUpdateRequest> validator,
        IRepoRepository repos,
        ITenantLookupRepository tenants,
        ILogger<RepoCustomDomainService> logger,
        INotificationService? notifications = null,
        // Optional like the notifications: without it no billing check runs. DI always supplies it.
        IReleaseBillingGuard? billingGuard = null)
    {
        _billingGuard = billingGuard;
        _validator = validator;
        _repos = repos;
        _tenants = tenants;
        _logger = logger;
        _notifications = notifications;
    }

    /// <summary>One repository's change: its final hosts in order, and those it did not hold before.</summary>
    private sealed record RepoPlan(RepoWithDomain Entry, string RepoId, List<string> Hosts, List<string> NewHosts);

    public async Task<BaseApiResponse> UpdateAsync(RepoDomainUpdateRequest request)
    {
        var tenantId = BlocksContext.GetContext()?.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId))
            return new BuildResponse { IsSuccess = false, Message = "Tenant context not found.", StatusCode = HttpStatusCode.BadRequest };

        // A missing body is R2, like an empty list (FluentValidation cannot validate a null instance).
        if (request is null)
            return RefusedForRequest("Repo domain list is required.");

        // Reservations this request inserted for a repository whose update has not succeeded yet.
        var pending = new List<string>();
        try
        {
            var validation = await _validator.ValidateAsync(request);
            if (!validation.IsValid)
                return Refused(validation.Errors.Select(e => (e.PropertyName, e.ErrorMessage)));

            var (plans, refusal) = await PlanAsync(request, tenantId);
            if (refusal is not null)
                return refusal;
            if (plans.Count == 0)
                return Saved(0);

            var (rows, domainRefusal) = await CheckDomainsAsync(plans, tenantId);
            if (domainRefusal is not null)
                return domainRefusal;

            // Last check before any write: the project's plan (billing) for the hosts new to their repositories.
            var billingRefusal = await CheckBillingAsync(plans, tenantId);
            if (billingRefusal is not null)
                return billingRefusal;

            return await WriteAsync(request, plans, rows, tenantId, pending);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving the custom domains of project {ProjectId} failed.", tenantId);
            await DeleteQuietlyAsync(pending);
            await NotifyFailedAsync();
            return new BuildResponse { IsSuccess = false, Message = "Something went wrong.", StatusCode = HttpStatusCode.BadRequest };
        }
    }

    public async Task<RepoCustomDomainUsage> GetUsageAsync(string projectId, string host)
    {
        var rows = await _repos.FindRepoCustomDomainsByHostAsync(projectId, host);
        foreach (var repoId in rows.Select(r => r.RepoId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            // GetRepo excludes archived repositories; the row may also outlive a host the repository dropped.
            var repo = await _repos.GetRepo(repoId, projectId);
            if (repo is not null && HostsOf(repo).Contains(host))
                return new RepoCustomDomainUsage(true, repo.ItemId, repo.RepoName);
        }
        return RepoCustomDomainUsage.NotInUse;
    }

    /// <summary>
    /// Check 5 for every entry (stops at the first refusal), and each changed repository's final hosts. An entry
    /// with neither a list nor a single domain leaves its repository unchanged and gets no plan.
    /// </summary>
    private async Task<(List<RepoPlan> Plans, BaseApiResponse? Refusal)> PlanAsync(RepoDomainUpdateRequest request, string tenantId)
    {
        var plans = new List<RepoPlan>();
        foreach (var entry in request.repoWithDomains)
        {
            var repoId = entry.RepoId.Trim();
            var repo = await _repos.GetRepo(repoId, tenantId);
            // The same project match as the update, so a repository that passes here is one the update can write.
            if (repo is null || !string.Equals(repo.ProjectId, tenantId, StringComparison.Ordinal))
                return ([], RefusedForRequest($"Repository {repoId} was not found in this project."));
            if (!await _repos.CanEditRepoAsync(repoId))
                return ([], RefusedForRequest($"You can't change the custom domains of repository {repoId}."));

            var requested = CustomDomainHost.Requested(entry);
            if (requested is null)
                continue;

            var stored = HostsOf(repo);
            var hosts = entry.CustomDeploymentDomains is not null
                ? CustomDomainHost.Hosts(requested)
                : WithPrimary(stored, CustomDomainHost.Normalize(entry.CustomDeploymentDomain));
            plans.Add(new RepoPlan(entry, repoId, hosts, hosts.Where(h => !stored.Contains(h)).ToList()));
        }
        return (plans, null);
    }

    /// <summary>A single domain replaces the primary, or moves to first place when the repository already has it.</summary>
    private static List<string> WithPrimary(List<string> stored, string primary) =>
        stored.Contains(primary)
            ? [primary, .. stored.Where(h => h != primary)]
            : [primary, .. stored.Skip(1).Where(h => h != primary)];

    private static List<string> HostsOf(Blocks.Genesis.Entities.Release.Repo repo) =>
        CustomDomainHost.Hosts(CustomDomainHost.StoredUrls(repo));

    /// <summary>
    /// Checks 6 and 7 for every new host (a host keeps its first failure), then check 8 for every final host. Also
    /// returns the reservation rows read for check 7, which include the changed repositories' own rows.
    /// </summary>
    private async Task<(List<RepoCustomDomain> Rows, BaseApiResponse? Refusal)> CheckDomainsAsync(List<RepoPlan> plans, string tenantId)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var newHosts = plans.SelectMany(p => p.NewHosts.Select(h => (p.RepoId, Host: h))).ToList();

        if (newHosts.Count > 0)
        {
            var verified = await VerifiedHostsAsync(tenantId);
            if (verified is null)
                return ([], RefusedForRequest("Couldn't check this project's domains. Try again."));
            foreach (var (_, host) in newHosts.Where(n => !verified.Contains(n.Host)))
                errors.TryAdd(host, $"{host} isn't a verified domain of this project. Add and verify it in Domains first.");
        }

        var rows = await _repos.FindRepoCustomDomainsAsync(tenantId,
            plans.Select(p => p.RepoId).ToList(), newHosts.Select(n => n.Host).Distinct(StringComparer.Ordinal).ToList());
        foreach (var (_, host) in newHosts.Where(n => rows.Any(r =>
                     r.RepoId != n.RepoId && CustomDomainHost.Normalize(r.CustomDeploymentDomain) == n.Host)))
            errors.TryAdd(host, $"{host} is already used by another repository. Remove it there first.");

        if (errors.Count == 0)
        {
            foreach (var host in plans.SelectMany(p => p.Hosts))
                await CheckDataRulesAsync(host, errors);
        }

        return errors.Count == 0 ? (rows, null) : ([], Refused(errors.Select(e => (e.Key, e.Value))));
    }

    /// <summary>
    /// <see cref="BillingOperations.CustomDomainAdd"/> for the hosts new to their repositories (quantity), with the project's
    /// current reservations (current). Null when allowed or nothing is added; else the 403 answer. Fails open.
    /// </summary>
    private async Task<BaseApiResponse?> CheckBillingAsync(List<RepoPlan> plans, string tenantId)
    {
        if (_billingGuard is null)
            return null;
        var added = plans.Sum(p => p.NewHosts.Count);
        if (added == 0)
            return null;

        long? current = null;
        try
        {
            current = await _repos.CountRepoCustomDomainsAsync(tenantId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or MongoException)
        {
            _logger.LogWarning(ex, "Could not count the custom domains of project {ProjectId} for billing; checking without a count.", tenantId);
        }

        var outcome = await _billingGuard.CheckAsync(tenantId, BillingOperations.CustomDomainAdd, added, current);
        if (!outcome.IsDenied)
            return null;

        _logger.LogInformation("Custom domains of project {ProjectId} refused by billing: {Reason}", tenantId, outcome.Refusal!.Reason);
        return BuildService.BillingDenied(outcome.Refusal);
    }

    /// <summary>Check 8: the Genesis data rules on the domain as CustomDeploymentUrl; a refusal keeps the rule's message.</summary>
    private async Task CheckDataRulesAsync(string host, Dictionary<string, string> errors)
    {
        try
        {
            await _repos.CheckRepoCustomDomainAsync(CustomDomainHost.ToStored(host));
        }
        catch (DataValidationException ex)
        {
            errors.TryAdd(host, ex.ToErrors().Values.FirstOrDefault() ?? ex.Message);
        }
    }

    /// <summary>The project's verified domains as hosts, read fresh; null when the read fails or finds no project.</summary>
    private async Task<HashSet<string>?> VerifiedHostsAsync(string tenantId)
    {
        Tenant? project;
        try
        {
            project = await _tenants.GetProjectAsync(tenantId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or MongoException)
        {
            _logger.LogWarning(ex, "Could not read the domains of project {ProjectId}.", tenantId);
            return null;
        }
        if (project is null)
            return null;

        return CustomDomainHost.Hosts((project.Applications ?? [])
                .Where(a => a is not null && a.IsDomainVerified)
                .Select(a => a.Domain))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Per repository: reserve its new hosts, update it, then free the hosts it dropped. A repository that no longer
    /// matches (deleted or archived meanwhile) gets its new reservations back out and refuses with R5.
    /// </summary>
    private async Task<BaseApiResponse> WriteAsync(
        RepoDomainUpdateRequest request, List<RepoPlan> plans, List<RepoCustomDomain> rows, string tenantId, List<string> pending)
    {
        var modified = 0;
        foreach (var plan in plans)
        {
            var own = rows.Where(r => r.RepoId == plan.RepoId && r.ProjectId == tenantId).ToList();
            var ownHosts = own.Select(r => CustomDomainHost.Normalize(r.CustomDeploymentDomain)).ToHashSet(StringComparer.Ordinal);
            var reservations = plan.Hosts.Where(h => !ownHosts.Contains(h))
                .Select(h => new RepoCustomDomain
                {
                    ItemId = Guid.NewGuid().ToString(),
                    ProjectId = tenantId,
                    ProjectEnv = request.ProjectEnv,
                    RepoId = plan.RepoId,
                    RepoUrl = plan.Entry.RepoUrl,
                    CustomDeploymentDomain = CustomDomainHost.ToStored(h)
                })
                .ToList();

            pending.AddRange(reservations.Select(r => r.ItemId));
            await _repos.InsertRepoCustomDomainsAsync(reservations);

            var result = await _repos.UpdateRepoCustomDomainsAsync(plan.RepoId, plan.Hosts.Select(CustomDomainHost.ToStored).ToList());
            if (!result.IsAcknowledged)
                throw new InvalidOperationException($"The custom domain update of repository {plan.RepoId} was not acknowledged.");
            if (result.MatchedCount == 0)
            {
                await DeleteQuietlyAsync(pending);
                return RefusedForRequest($"Repository {plan.RepoId} was not found in this project.");
            }
            pending.Clear();
            modified += result.ModifiedCount;

            await FreeDroppedAsync(plan, own);
        }
        return Saved(modified);
    }

    /// <summary>
    /// Deletes the repository's rows whose host left its list. The repository is already correct, so a failure is
    /// only logged: the leftover rows keep those hosts reserved for it until its next successful save.
    /// </summary>
    private async Task FreeDroppedAsync(RepoPlan plan, List<RepoCustomDomain> own)
    {
        var dropped = own.Where(r => !plan.Hosts.Contains(CustomDomainHost.Normalize(r.CustomDeploymentDomain)))
            .Select(r => r.ItemId)
            .ToList();
        try
        {
            await _repos.DeleteRepoCustomDomainsAsync(dropped);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not free the dropped custom domains of repository {RepoId}.", plan.RepoId);
        }
    }

    private async Task DeleteQuietlyAsync(List<string> itemIds)
    {
        if (itemIds.Count == 0)
            return;
        try
        {
            await _repos.DeleteRepoCustomDomainsAsync(itemIds.ToList());
            itemIds.Clear();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not delete {Count} custom domain reservations of a failed save.", itemIds.Count);
        }
    }

    private Task NotifyFailedAsync()
    {
        var context = BlocksContext.GetContext();
        return NotificationService.SafeSendAsync(_notifications, _logger, context?.TenantId, FailedNotification,
            new[] { context?.UserId },
            NotificationService.BuildPayload(FailedNotification, "Custom domain update failed",
                "Updating the custom domain of the deployment failed.", false, ("projectId", context?.TenantId)));
    }

    private static BuildResponse Saved(int modified) => new()
    {
        IsSuccess = true,
        Message = $"Modified: {modified} repository custom domains",
        StatusCode = HttpStatusCode.OK
    };

    private static BuildResponse RefusedForRequest(string message) => Refused([(RequestKey, message)]);

    /// <summary>The refusal envelope; a key keeps its first message, so two errors on one key never throw.</summary>
    private static BuildResponse Refused(IEnumerable<(string Key, string Message)> errors)
    {
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, message) in errors)
            byKey.TryAdd(key ?? string.Empty, message);
        return new BuildResponse
        {
            IsSuccess = false,
            Message = NotSavedMessage,
            StatusCode = HttpStatusCode.BadRequest,
            Errors = byKey
        };
    }
}
