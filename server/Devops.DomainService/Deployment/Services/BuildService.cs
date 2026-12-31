using Blocks.Genesis.Entities.Release;
using Blocks.Genesis;
using Blocks.Genesis.DataAccess.Rules;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using FluentValidation;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.VersionControlSystems.Interfaces;
using Devops.DomainService.VersionControlSystems.Services;
using Microsoft.Extensions.Logging;
using Devops.DomainService.VersionControlSystems.Models.Dtos;
using System.Text.Json;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.AnalyticsTool.Services.Sca;
using Devops.DomainService.AnalyticsTool.Services.Capture;
using Devops.DomainService.Shared.Utilities;
using Devops.DomainService.Billing;

namespace Devops.DomainService.Deployment.Services;

public class BuildService : IBuildService
{
    private const string CustomDomainFailedNotification = "release-custom-domain-failed";

    private readonly ILogger<BuildService> _logger;
    private readonly IBuildRepository _buildRepository;
    private readonly IRepoRepository _repoRepository;
    private readonly PipelineRunService _pipelineRunService;
    private readonly IDeploymentModeService _deploymentModeService;
    private readonly IVersionControlService _githubService;
    private readonly IRepoCustomDomainService _repoCustomDomains;
    private readonly IMessageClient _messageClient;
    private readonly IMonitorProvisioningService _monitorProvisioningService;
    private readonly INotificationService? _notificationService;
    private readonly IReleaseBillingGuard? _billingGuard;

    public BuildService(
                        ILogger<BuildService> logger,
                        BuildAndRepoRepositories repositories,
                        IVersionControlService githubService,
                        PipelineRunService pipelineRunService,
                        IDeploymentModeService deploymentModeService,
                        IRepoCustomDomainService repoCustomDomains,
                        DeploymentFollowUps followUps,
                        // Optional: without it no billing check runs (every build proceeds). DI always supplies it.
                        IReleaseBillingGuard? billingGuard = null)
    {
        _billingGuard = billingGuard;
        _notificationService = followUps.Notifications;
        _monitorProvisioningService = followUps.MonitorProvisioning;
        _logger = logger;
        _buildRepository = repositories.Builds;
        _repoRepository = repositories.Repos;
        _repoCustomDomains = repoCustomDomains;
        _githubService = githubService;
        _pipelineRunService = pipelineRunService;
        _deploymentModeService = deploymentModeService;
        _messageClient = followUps.MessageClient;
    }

    /// <summary>Starts a build as it stands, with no deployment-mode step (the push path).</summary>
    public Task<BuildResponse> Build(BuildRequest request, Repo? repo = null) =>
        Build(request, repo, repo?.ProjectId ?? BlocksContext.GetContext()?.TenantId, DeployMode.None);

    /// <summary>
    /// Whether a build runs the deployment-mode step first, and the mode the caller asked for. Deploys asked for by a
    /// user (run-build, manual) do; push-triggered builds do not, so they never call GitHub (budget P6).
    /// </summary>
    private sealed record DeployMode(bool Apply, string? RequestedType, string? RequestedTarget = null)
    {
        public static readonly DeployMode None = new(false, null);
    }

    private async Task<BuildResponse> Build(BuildRequest request, Repo? repo, string? targetTenantId, DeployMode deployMode)
    {
        _logger.LogInformation("Build(): Starting build process for repo.");
        var modeStep = DeployModeStep.Unchanged;

        try
        {
            if (repo is null)
                throw new InvalidOperationException("Repository not found.");
            if (string.IsNullOrWhiteSpace(targetTenantId)
                || (!string.IsNullOrWhiteSpace(repo.ProjectId)
                    && !string.Equals(repo.ProjectId, targetTenantId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The repository does not belong to the requested project tenant.");

            var tenantId = targetTenantId;
            var blocksUserId = BuildUserId(repo, tenantId);
            // The static site / container choice first: a refusal changes nothing.
            var targetRefusal = await ApplyDeployTargetAsync(repo, deployMode.RequestedTarget, tenantId);
            if (targetRefusal is not null)
                return new BuildResponse { Message = targetRefusal, IsSuccess = false, StatusCode = HttpStatusCode.BadRequest };
            // Rules on the repo first, so a refused repo leaves no namespace, pipeline or GitHub webhook behind.
            await _repoRepository.CheckRepoAsync(repo, tenantId);
            // Then the project's plan (billing): a build that billing refuses starts nothing and changes nothing (403).
            var billingRefusal = await CheckBillingAsync(tenantId, repo);
            if (billingRefusal is not null)
                return billingRefusal;
            // The GitHub webhook matches the deployment mode before anything starts: a refusal starts nothing.
            if (deployMode.Apply)
            {
                modeStep = await _deploymentModeService.ApplyBeforeDeployAsync(repo, deployMode.RequestedType, tenantId, blocksUserId);
                if (modeStep.Refusal is not null)
                    return modeStep.Refusal;
            }
            var (pipelineRunNameGuid, buildImageName, paramNamespace, errorMessage) =
                await _pipelineRunService.CreateNamespaceAsync(repo, tenantId, blocksUserId);
         
            if (pipelineRunNameGuid == null || buildImageName == null) 
            {
                _logger.LogInformation($"Failed to initiate pipeline.");
                return new BuildResponse
                {
                    Message = AfterModeStep(modeStep, $"Failed to initiate pipeline. {errorMessage}"),
                    IsSuccess = false,
                    StatusCode = HttpStatusCode.BadRequest,
                    Warning = modeStep.Warning
                };
            }
            var repoUpdate = await this.RepositoryUpdateForBuild(repo, request, tenantId, paramNamespace);

            if (!repoUpdate)
            {
                // The namespace is the only handle the delete path will ever have on this deployment, so a
                // failed write is worth shouting about even though the pipeline itself is already running.
                _logger.LogError(
                    "Failed to persist deployment namespace '{ParamNamespace}' for repo {RepoId}. Deleting this deployment from the product will not be possible until it is redeployed.",
                    paramNamespace, repo.ItemId);
            }

            Build build = await SaveBuild(repo, request, buildImageName, blocksUserId, pipelineRunNameGuid, tenantId);


            try
            {
                PostBuildQueue postBuildQueue = new PostBuildQueue
                {
                    ProjectKey = build.ProjectId,
                    PipelineRunName = build.PipelineRunName,
                    PipelineType = PipelineTypes.RepoDeployment,
                    PipelineEventType = PipelineEventTypes.RetrieveLog
                };
                await _messageClient.SendToConsumerAsync(new ConsumerMessage<PostBuildQueue> { ConsumerName = CloudBuildConstants.POST_BUILD_LISTENER, Payload = postBuildQueue});
            }
            catch (Exception ex)
            {
                _logger.LogError($"Failed to push data to queue. Error: {ex.Message}");
            }

            BuildResponse buildResponse = new BuildResponse
            {
                buildId = build.ItemId,
                Message = "Pipeline created successfully",
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK,
                Warning = modeStep.Warning
            };
            return buildResponse;
        }
        catch (DataValidationException e)
        {
            _logger.LogWarning(e, "Build(): the repository was refused by a validation rule.");
            return RefusedByRule(e);
        }
        catch (Exception e)
        {
            _logger.LogError($"Internal server error: {e.Message}");
            return new BuildResponse
            {
                Message = AfterModeStep(modeStep, e.Message),
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Warning = modeStep.Warning
            };
        }
    }

    /// <summary>
    /// Asks billing whether the project may start this build (<see cref="BillingOperations.BuildStart"/>) and deploy it
    /// (<see cref="BillingOperations.Deploy"/>; every Release pipeline deploys). Null when both may run, else the 403 answer.
    /// Fails open: billing not configured or not answering never stops a build.
    /// </summary>
    private async Task<BuildResponse?> CheckBillingAsync(string tenantId, Repo repo)
    {
        if (_billingGuard is null)
            return null;

        foreach (var operation in new[] { BillingOperations.BuildStart, BillingOperations.Deploy })
        {
            var outcome = await _billingGuard.CheckAsync(tenantId, operation);
            if (!outcome.IsDenied)
                continue;

            _logger.LogInformation("Build(): refused by billing. tenant={TenantId} repo={RepoId} operation={Operation} reason={Reason}",
                tenantId, repo.ItemId, operation, outcome.Refusal!.Reason);
            return BillingDenied(outcome.Refusal);
        }
        return null;
    }

    /// <summary>The 403 answer of a build billing refused: Release's envelope with <c>errors.billing</c> and the billing object.</summary>
    public static BuildResponse BillingDenied(BillingRefusal refusal) => new()
    {
        IsSuccess = false,
        StatusCode = HttpStatusCode.Forbidden,
        Message = refusal.Message,
        Errors = BillingRefusals.Errors(refusal),
        Billing = refusal
    };

    /// <summary>The signed-in user when they act in this tenant, otherwise the repository's creator (pushes).</summary>
    private static string BuildUserId(Repo repo, string tenantId)
    {
        var blocksContext = BlocksContext.GetContext();
        return string.Equals(blocksContext?.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(blocksContext?.UserId)
                ? blocksContext.UserId
                : repo.CreatedBy;
    }

    /// <summary>
    /// Puts the deploy target on the in-memory repository: the run reads it, and the deploy writes the repository back
    /// whole. Returns why the deploy must not start, or null; a refused repository is left as it was.
    /// </summary>
    private async Task<string?> ApplyDeployTargetAsync(Repo repo, string? requestedTarget, string tenantId)
    {
        var target = _pipelineRunService.DecideDeployTarget(repo, requestedTarget);
        if (target.Refusal is not null)
            return target.Refusal;
        if (target.IsChange && await HasRunningBuild(repo.ItemId, tenantId))
            return DeployTargets.RunningMessage;

        repo.DeployTarget = target.Target;
        // Carried over for repositories from before the choice, which look unlocked as soon as they have a target.
        repo.DeployTargetLocked = target.IsLocked;
        return null;
    }

    /// <summary>A deploy that failed after switching Git based deployment on says so: the switch stays (C14).</summary>
    private static string AfterModeStep(DeployModeStep modeStep, string message) =>
        modeStep.TurnedAutoOn ? DeploymentModeService.PipelineFailedAfterTurningAutoOn(message) : message;

    /// <summary>
    /// Tears a deployment down completely: cancels any in-flight build, deletes the Kubernetes namespace the
    /// deployment owns, then clears the recorded namespace. The namespace acted on is only ever the one
    /// captured at deploy time - it is never recomputed or derived.
    /// </summary>
    public async Task<BaseApiResponse> DeleteDeployment(string repoId)
    {
        var blocksContext = BlocksContext.GetContext();
        return await DeleteDeployment(repoId, blocksContext?.TenantId, blocksContext?.UserId);
    }

    /// <summary>
    /// Tenant-explicit form of <see cref="DeleteDeployment(string)"/>, for callers with no ambient
    /// <see cref="BlocksContext"/> - the queue-driven teardown runs in the worker, off any request.
    /// </summary>
    public async Task<BaseApiResponse> DeleteDeployment(string repoId, string? tenantId, string? blocksUserId = null)
    {
        if (string.IsNullOrWhiteSpace(repoId))
        {
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "Repo id is required"
            };
        }

        // Resolves through GetRepo, which excludes archived repositories on purpose: an id-driven caller
        // must not be able to act on a repository that has been retired.
        var repo = await _repoRepository.GetRepo(repoId, tenantId);
        if (repo is null)
        {
            // 404 rather than 403 so a caller cannot probe for another tenant's repositories.
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.NotFound,
                Message = "Repository not found."
            };
        }

        return await DeleteDeployment(repo, tenantId, blocksUserId);
    }

    /// <summary>
    /// Tears down a repository the caller has already loaded. This is the form the queue-driven teardown
    /// uses: it holds the <see cref="Repo"/> already, and re-resolving by id would send it back through
    /// <see cref="IRepoRepository.GetRepo(string, string)"/>, which filters archived repositories out -
    /// so a repository archived upstream could never have its namespace destroyed.
    /// </summary>
    public async Task<BaseApiResponse> DeleteDeployment(Repo repo, string? tenantId, string? blocksUserId = null)
        => await DeleteDeploymentCore(repo, tenantId, null, blocksUserId);

    // Deletion follows the persisted placement even after blocks-os disables the tenant.
    public Task<BaseApiResponse> DeleteDeployment(Repo repo, Tenant project, string? blocksUserId = null)
        => DeleteDeploymentCore(repo, project.TenantId, project, blocksUserId);

    private async Task<BaseApiResponse> DeleteDeploymentCore(
        Repo repo, string? tenantId, Tenant? project, string? blocksUserId)
    {
        ArgumentNullException.ThrowIfNull(repo);

        var repoId = repo.ItemId;
        var namespaceName = repo.DeployedNamespace;

        if (string.IsNullOrWhiteSpace(namespaceName))
        {
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "This deployment has no recorded namespace. Redeploy the repository before deleting."
            };
        }

        if (PipelineRunService.IsProtectedNamespace(namespaceName))
        {
            _logger.LogError(
                "Refused to delete protected namespace '{NamespaceName}' recorded on repo {RepoId}.",
                namespaceName, repoId);
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = $"Refusing to delete protected namespace '{namespaceName}'."
            };
        }

        // Cancel first. A namespace deleted underneath a running pipeline gets recreated by its deploy-app
        // step, leaving a live deployment the product believes is gone and can no longer reach.
        var (cancelledBuilds, cancelFailure) = await CancelInFlightBuilds(repoId, tenantId, project);
        if (cancelFailure is not null)
        {
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = cancelFailure
            };
        }

        var (deleted, alreadyGone, deleteError) = await _pipelineRunService.DeleteNamespaceAsync(namespaceName);
        if (!deleted)
        {
            _logger.LogError(
                "Delete deployment failed. user={BlocksUserId} tenant={TenantId} repo={RepoId} namespace={NamespaceName} outcome=k8s-rejected reason={DeleteError}",
                blocksUserId, tenantId, repoId, namespaceName, deleteError);
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = $"Failed to delete deployment: {deleteError}"
            };
        }

        var cleared = project is null
            ? await _repoRepository.ClearDeployedNamespace(repoId, tenantId, EventStatus.DELETED)
            : await _repoRepository.ClearDeployedNamespace(repoId, project, EventStatus.DELETED);
        if (!cleared)
        {
            _logger.LogError(
                "Delete deployment partially failed. user={BlocksUserId} tenant={TenantId} repo={RepoId} namespace={NamespaceName} outcome=db-write-failed",
                blocksUserId, tenantId, repoId, namespaceName);
            return new BaseApiResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "The deployment was removed from the cluster but its record could not be updated. Retry the delete to reconcile."
            };
        }

        // Only the user-driven delete tells people; the project teardown reports its own failures.
        if (project is null)
        {
            var deletedRecipients = await NotificationService.ResolveRecipientsAsync(_repoRepository, _logger, tenantId, blocksUserId);
            await NotificationService.SafeSendAsync(_notificationService, _logger, tenantId, "release-deployment-deleted", deletedRecipients,
                NotificationService.BuildPayload("release-deployment-deleted", "Deployment deleted",
                    "A deployment was deleted.", true, ("repoId", repoId), ("projectId", tenantId)));
        }

        _logger.LogInformation(
            "Delete deployment succeeded. user={BlocksUserId} tenant={TenantId} repo={RepoId} namespace={NamespaceName} alreadyGone={AlreadyGone} cancelledBuilds={CancelledBuilds}",
            blocksUserId, tenantId, repoId, namespaceName, alreadyGone, string.Join(",", cancelledBuilds));

        return new BaseApiResponse
        {
            IsSuccess = true,
            StatusCode = HttpStatusCode.OK,
            Message = DeleteOutcomeMessage(alreadyGone, cancelledBuilds.Count),
            Data = new
            {
                RepoId = repoId,
                Namespace = namespaceName,
                AlreadyGone = alreadyGone,
                CancelledBuilds = cancelledBuilds
            }
        };
    }

    private static string DeleteOutcomeMessage(bool alreadyGone, int cancelledCount)
    {
        if (alreadyGone)
            return "Deployment was already deleted.";

        return cancelledCount > 0
            ? "In-progress build cancelled. Deployment deletion started."
            : "Deployment deletion started.";
    }

    /// <summary>
    /// Cancels every build of this repo that has not reached a terminal status.
    /// </summary>
    /// <returns>The PipelineRuns actually cancelled, and a failure message if any cancellation was rejected.</returns>
    private async Task<(List<string> Cancelled, string Failure)> CancelInFlightBuilds(
        string repoId, string tenantId, Tenant? project)
    {
        var cancelled = new List<string>();

        // Tenant-explicit: in the worker there is no ambient tenant to fall back on, and guessing one
        // would read a different project's builds, find nothing in flight, and skip the cancel entirely.
        var builds = project is null
            ? await _buildRepository.GetBuilds(repoId, tenantId)
            : await _buildRepository.GetBuilds(repoId, project);
        if (builds is null || builds.Count == 0)
            return (cancelled, null);

        var inFlightRunNames = builds
            .Where(build => !string.IsNullOrWhiteSpace(build.PipelineRunName)
                            && !PipeLineTaskConstants.TermialStatus.Contains(build.Status, StringComparer.OrdinalIgnoreCase))
            .Select(build => build.PipelineRunName)
            .ToList();

        foreach (var pipelineRunName in inFlightRunNames)
        {
            var (wasCancelled, failure) = await CancelIfStillRunning(pipelineRunName, tenantId, project);
            if (failure is not null)
                return (cancelled, failure);
            if (wasCancelled)
                cancelled.Add(pipelineRunName);
        }

        return (cancelled, null);
    }

    /// <summary>
    /// Cancels one PipelineRun if it is actually still running, and relabels its build as cancelled.
    /// </summary>
    /// <returns>Whether it was cancelled, and a failure message that must stop the delete.</returns>
    private async Task<(bool Cancelled, string Failure)> CancelIfStillRunning(
        string pipelineRunName, string tenantId, Tenant? project)
    {
        // Ask before cancelling. A build record whose status was never advanced to a terminal value
        // looks in-flight forever, and cancelling it would demand `patch` on pipelineruns for a run
        // that finished long ago. Reading only needs `get`, which the status polling already uses.
        var (isRunning, stateError) = await _pipelineRunService.IsPipelineRunRunningAsync(pipelineRunName);

        if (stateError is not null)
        {
            // Deleting the namespace without knowing whether a pipeline is live risks it being
            // recreated by deploy-app, so an unreadable state stops the delete just like a failed cancel.
            return (false, $"Could not determine whether the build '{pipelineRunName}' is still running: {stateError}. Deployment was not deleted.");
        }

        if (!isRunning)
        {
            // Finished or already reaped. Its recorded status is merely stale, and we cannot tell what it
            // finished as, so leave it rather than mislabelling a success as cancelled.
            return (false, null);
        }

        var (success, alreadyGone, error) = await _pipelineRunService.CancelPipelineRunAsync(pipelineRunName);

        if (!success)
        {
            return (false, $"Could not cancel the in-progress build '{pipelineRunName}': {error}. Deployment was not deleted.");
        }

        if (alreadyGone)
        {
            // It finished between the check and the cancel - nothing was running, nothing to relabel.
            return (false, null);
        }

        if (project is null)
            await _buildRepository.UpdateBuildStatus(pipelineRunName, EventStatus.CANCELLED, tenantId);
        else
            await _buildRepository.UpdateBuildStatus(pipelineRunName, EventStatus.CANCELLED, project);
        await EndPendingReportsOfCancelledBuild(pipelineRunName, tenantId, project);
        return (true, null);
    }

    /// <summary>
    /// A cancelled build's scans will not finish, so its still-Pending SAST/SCA reports become NotRun. Best effort:
    /// a report left Pending reads as Failed two hours after the build started, and the delete goes on either way.
    /// </summary>
    private async Task EndPendingReportsOfCancelledBuild(string pipelineRunName, string tenantId, Tenant? project)
    {
        foreach (var kind in new[] { AnalysisReportKind.Sast, AnalysisReportKind.Sca })
        {
            try
            {
                await AnalysisReportUpdates.EndPendingAsync(_buildRepository, _notificationService, _logger,
                    new AnalysisReportUpdates.PendingReportEnd(pipelineRunName, kind,
                        AnalysisReportStatus.NotRun, AnalysisReportUpdates.CancelledMessage, project?.TenantId ?? tenantId, project));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not end the {Kind} report of cancelled build {PipelineRunName}.", kind, pipelineRunName);
            }
        }
    }

    public async Task<Build?> SaveBuild(Repo repo, BuildRequest request, string buildImageName, string blocksUserId, string pipelineRunNameGuid)
        => await SaveBuild(repo, request, buildImageName, blocksUserId, pipelineRunNameGuid, null);

    private async Task<Build?> SaveBuild(
        Repo repo, BuildRequest request, string buildImageName, string blocksUserId, string pipelineRunNameGuid,
        string? tenantId)
    {
        var build = new Build
        {
            ItemId = Guid.NewGuid().ToString(),
            RepoId = repo.ItemId,
            RepoName = repo.RepoName,
            RepoUrl = repo.RepoUrl,
            Branch = request.branch,
            ImageName = buildImageName,
            BlocksUserId = blocksUserId,
            PipelineRunName = pipelineRunNameGuid,
            CreatedDate = DateTime.UtcNow,
            LastUpdatedDate = DateTime.UtcNow,
            CreatedBy = blocksUserId,
            DefaultDeploymentUrl = repo.DefaultDeploymentUrl,
            CustomDeploymentUrl = repo.CustomDeploymentUrl,
            // A snapshot of the domains this build deploys to; null when the repository has no list.
            CustomDeploymentUrls = repo.CustomDeploymentUrls is { Count: > 0 } urls ? [.. urls] : null,
            IsCustomDomainOnly = repo.IsCustomDomainOnly,
            DeployTarget = repo.DeployTarget,
            ProjectId = repo.ProjectId,
            ProjectName = repo.ProjectName,
            // The Worker fills these in from the build's own scans once the pipeline finishes.
            SastReport = new SastReport { Status = AnalysisReportStatus.Pending, Attempts = 0 },
            ScaReport = new ScaReport { Status = AnalysisReportStatus.Pending, Attempts = 0 },
        };
        if (string.IsNullOrWhiteSpace(tenantId))
            await _buildRepository.SaveBuild(build);
        else
            await _buildRepository.SaveBuild(build, tenantId);

        return build;
    }

    public async Task<Build?> GetBuildWithRepo(string buildId)
    {
        var builds = await _buildRepository.GetBuildForView(buildId);
        if (builds != null)
            return builds;
        return null;
    }

    public async Task<IReadOnlyList<RepoWithBuildsResponse>> GetRepos(string projectId)
    {
        var result = await _repoRepository.GetReposWithBuildsAsync(projectId);
        return result;
    }


    /// <summary>
    /// Saves a repository's Settings. A switch to Git based deployment needs a working GitHub webhook and is
    /// refused, with nothing saved, without one; see <see cref="IDeploymentModeService.SaveSettingsAsync"/>.
    /// </summary>
    public async Task<RepoSettingsUpdateResponse> UpdateRepo(RepoUpdateRequest request)
    {
        Repo repo = await _repoRepository.GetRepo(request.RepoId);
        if (repo is null)
        {
            return new RepoSettingsUpdateResponse()
            {
                IsSuccess = false,
                Message = "Repository not found.",
                StatusCode = HttpStatusCode.BadRequest
            };
        }

        if (!string.IsNullOrWhiteSpace(request.HostingProviderId) && !string.IsNullOrWhiteSpace(request.RegionId) && !string.IsNullOrWhiteSpace(request.MachineConfigId))
            request.deploySettings = await _repoRepository.GetDeploySettings(request.HostingProviderId, request.RegionId, request.MachineConfigId);

        if (!string.IsNullOrWhiteSpace(request.DeploymentType))
            request.DeploymentType = DeploymentModeService.Normalize(request.DeploymentType);

        // The acting user's own token, and the hook URL of the tenant the repository was read from.
        var context = BlocksContext.GetContext();
        var tenantId = string.IsNullOrWhiteSpace(repo.ProjectId) ? context?.TenantId : repo.ProjectId;
        return await _deploymentModeService.SaveSettingsAsync(repo, request, tenantId ?? string.Empty, context?.UserId);
    }


    public DeployTargetInfo GetDeployTarget(Repo repo) => _pipelineRunService.DescribeDeployTarget(repo);

    /// <summary>
    /// Whether a deploy of this repository is running now. Asks Tekton for every build without a final status, because
    /// a build whose status was never finished would otherwise look like it runs forever.
    /// </summary>
    private async Task<bool> HasRunningBuild(string repoId, string tenantId)
    {
        var builds = await _buildRepository.GetBuilds(repoId, tenantId) ?? [];
        foreach (var name in builds
            .Where(build => !string.IsNullOrWhiteSpace(build.PipelineRunName)
                            && !PipeLineTaskConstants.TermialStatus.Contains(build.Status, StringComparer.OrdinalIgnoreCase))
            .Select(build => build.PipelineRunName))
        {
            var (isRunning, _) = await _pipelineRunService.IsPipelineRunRunningAsync(name);
            if (isRunning)
                return true;
        }

        return false;
    }

    public async Task<BuildResponse> ManualBuild(RepoBuildRequest request)
    {
        Repo repo = await _repoRepository.GetRepo(request.RepoId);
        if (repo != null)
        {
            BuildRequest buildRequest = new BuildRequest()
            {
                repoName = repo.RepoName,
                repoUrl = repo.RepoUrl,
                branch = repo.Branch,
                deploymentUrl = repo.DefaultDeploymentUrl,
                projectName = repo.ProjectName,
                hostingProviderId = repo?.DeploySettings?.HostingProvider.Id,
                regionId = repo?.DeploySettings?.Region.Id,
                machineConfigId = repo?.DeploySettings?.MachineConfig.Id,
                deploymentType = repo.DeploymentType
            };
            return await Build(buildRequest, repo, repo.ProjectId ?? BlocksContext.GetContext()?.TenantId,
                new DeployMode(true, request.DeploymentType, request.DeployTarget));
        }
        return new BuildResponse
        {
            Message = "Repo not found.",
            IsSuccess = false, 
            StatusCode = HttpStatusCode.OK
        };
    }

    public async Task<BuildResponse> RunBuild(RepoBuildRequest request)
    {
        try
        {
            Repo repo = await _repoRepository.GetRepo(request.RepoId);

            if (repo != null)
            {
                var (branchExists, errorMessage) = await _githubService.GetRepoBranchByName(repo.RepoName, repo.Branch);
                if (!branchExists)
                {
                    return new BuildResponse
                    {
                        Message = $"Failed to initiate build. {errorMessage}",
                        IsSuccess = false,
                        StatusCode = HttpStatusCode.BadRequest
                    };
                }
                BuildRequest buildRequest = new BuildRequest()
                {
                    repoName = repo.RepoName,
                    repoUrl = repo.RepoUrl,
                    branch = repo.Branch,
                    deploymentUrl = repo.DefaultDeploymentUrl,
                    projectName = repo.ProjectName,
                    hostingProviderId = repo?.DeploySettings?.HostingProvider?.Id ?? request.hostingProviderId,
                    regionId = repo?.DeploySettings?.Region?.Id ?? request.regionId,
                    machineConfigId = repo?.DeploySettings?.MachineConfig?.Id ?? request.machineConfigId,
                    deploymentType = repo.DeploymentType
                };
                var buildResponse = await Build(buildRequest, repo, repo.ProjectId ?? BlocksContext.GetContext()?.TenantId,
                    new DeployMode(true, request.DeploymentType, request.DeployTarget));
                if (buildResponse.IsSuccess && request.viewInBlocksMonitor)
                    buildResponse.monitorError = await _monitorProvisioningService.CreateMonitorForRepoAsync(repo);
                if (!string.IsNullOrWhiteSpace(buildResponse.monitorError))
                    await NotificationService.SafeSendAsync(_notificationService, _logger, repo.ProjectId ?? BlocksContext.GetContext()?.TenantId, CustomDomainFailedNotification,
                        new[] { BlocksContext.GetContext()?.UserId },
                        NotificationService.BuildPayload(CustomDomainFailedNotification, "Monitor entry not created",
                            "The monitor entry of the deployment could not be created.", false, ("repoId", repo.ItemId)));
                return buildResponse;
            }
            return new BuildResponse
            {
                Message = "Repo not found.",
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest
            };
        }
        catch (Exception ex)
        {
            return new BuildResponse
            {
                IsSuccess = false,
                Message = ex.Message,
                StatusCode = HttpStatusCode.BadRequest
            };
        }
        
    }
    /// <summary>Saves the repositories' custom domains (<c>repo-update</c>); see <see cref="IRepoCustomDomainService.UpdateAsync"/>.</summary>
    public Task<BaseApiResponse> UpdateRepoDomain(RepoDomainUpdateRequest request) => _repoCustomDomains.UpdateAsync(request);

    /// <summary>A save a validation rule refused: 400, with the rule's message per property.</summary>
    private static BuildResponse RefusedByRule(DataValidationException exception) => new()
    {
        Message = exception.Message,
        Errors = exception.ToErrors(),
        IsSuccess = false,
        StatusCode = HttpStatusCode.BadRequest
    };

    private async Task<bool> RepositoryUpdateForBuild(
        Repo repo, BuildRequest request, string tenantId, string paramNamespace = null)
    {
        DeploySettings deploySettings = null;

        if (repo.DeploySettings == null)
        {
            deploySettings = await _repoRepository.GetDeploySettings(
                request.hostingProviderId,
                request.regionId,
                request.machineConfigId
            );
            repo.DeploySettings = deploySettings;
        }
        repo.LastDeploymentDate = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(paramNamespace))
        {
            // Stored verbatim from the builder. Never recompute this later - see PipelineRunSettings.ParamNamespace.
            repo.DeployedNamespace = paramNamespace;
        }

        // Kept by a later container deploy: it is the only record that there are files to remove.
        if (DeployTargets.IsBlob(repo.DeployTarget))
            repo.DeployedBlobContainer = DeployTargets.BlobContainerOf(repo);

        return await _repoRepository.UpdateRepo(repo, tenantId);
    }

    public async Task<BuildResponse> HandleWebhookEventAsync(string eventType, string rawJson, string tenantId)
    {
        switch (eventType)
        {
            case "push":

                var pushEvent = JsonSerializer.Deserialize<PushEvent>(rawJson)!;
                string[] parts = pushEvent.Ref.Split('/');
                string branch = parts[parts.Length - 1];

                Repo repo = await _repoRepository.GetRepoByBranch(tenantId, pushEvent.repository.fullName, branch);
                if (repo is not null && repo.DeploymentType == RepoDeploymentType.Auto)
                {
                    if (!string.Equals(repo.ProjectId, tenantId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Webhook target does not match the repository project.");
                    BuildRequest buildRequest = new BuildRequest()
                    {
                        repoName = repo.RepoName,
                        repoUrl = repo.RepoUrl,
                        branch = repo.Branch,
                        deploymentUrl = repo.DefaultDeploymentUrl,
                        projectName = repo.ProjectName,
                        hostingProviderId = repo?.DeploySettings?.HostingProvider.Id,
                        regionId = repo?.DeploySettings?.Region.Id,
                        machineConfigId = repo?.DeploySettings?.MachineConfig.Id,
                        deploymentType = repo.DeploymentType
                    };
                    _logger.LogInformation($"{pushEvent.commits?.Count ?? 0} commit(s) pushed to {pushEvent.Ref} in {pushEvent.repository.fullName} by {pushEvent.pusher.name}");
                    await SaveWbhook(rawJson, repo, tenantId);
                    var autoResponse = await Build(buildRequest, repo, tenantId, DeployMode.None);
                    var autoRecipients = await NotificationService.ResolveRecipientsAsync(_repoRepository, _logger, tenantId, repo.CreatedBy);
                    await NotificationService.SafeSendAsync(_notificationService, _logger, tenantId, "release-auto-deploy-status", autoRecipients,
                        NotificationService.BuildPayload("release-auto-deploy-status",
                            autoResponse.IsSuccess ? "Automatic deployment started" : "Automatic deployment could not start",
                            autoResponse.IsSuccess ? "A push to the repository started a deployment." : "A push to the repository could not start a deployment.",
                            autoResponse.IsSuccess,
                            ("repoId", repo.ItemId), ("buildId", autoResponse.buildId), ("branch", repo.Branch), ("projectId", tenantId)));
                    return autoResponse;
                }
                break;

            default:
                _logger.LogInformation($"Unhandled event type: {eventType}");
                break;
        }

        return new BuildResponse
        {
            Message = "Build not triggered.",
            IsSuccess = false,
            StatusCode = HttpStatusCode.OK
        }; ;
    }


    public async Task<bool> SaveWbhook(string rawJson, Repo repo, string tenantId)
    {
        try
        {
            _logger.LogInformation($"Saving webhook information.");
            RepositoryWebhook repoSitoryWebhook = FromWebhookPayload(rawJson, repo);
            bool result = await _buildRepository.SaveWebhook(repoSitoryWebhook, tenantId);
            _logger.LogInformation($"Saved webhook information successfully");
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to save webhook information for {ex.Message}");
            return false;
        }
    }

    private static RepositoryWebhook FromWebhookPayload(string jsonPayload, Repo repo)
    {
        using var doc = JsonDocument.Parse(jsonPayload);
        var root = doc.RootElement;

        var repoWebhook = new RepositoryWebhook
        {
            ItemId = Guid.NewGuid().ToString(),
            RepoId = repo.ItemId,
            RepoUrl = root.GetProperty("repository").GetProperty("html_url").GetString(),

            Ref = root.GetProperty("ref").GetString(),
            BeforeSha = root.GetProperty("before").GetString(),
            AfterSha = root.GetProperty("after").GetString(),

            HeadCommitSha = root.GetProperty("head_commit").GetProperty("id").GetString(),
            HeadCommitMessage = root.GetProperty("head_commit").GetProperty("message").GetString(),
            HeadCommitTimestamp = root.GetProperty("head_commit").GetProperty("timestamp").GetDateTime(),
            HeadCommitUrl = root.GetProperty("head_commit").GetProperty("url").GetString(),

            AuthorName = root.GetProperty("head_commit").GetProperty("author").GetProperty("name").GetString(),
            AuthorEmail = root.GetProperty("head_commit").GetProperty("author").GetProperty("email").GetString(),

            CommitterName = root.GetProperty("head_commit").GetProperty("committer").GetProperty("name").GetString(),
            CommitterEmail = root.GetProperty("head_commit").GetProperty("committer").GetProperty("email").GetString(),

            PusherName = root.GetProperty("pusher").GetProperty("name").GetString(),
            PusherEmail = root.GetProperty("pusher").GetProperty("email").GetString(),
            CreatedDate = DateTime.UtcNow,
            LastUpdatedDate = DateTime.UtcNow
        };

        return repoWebhook;
    }
}
