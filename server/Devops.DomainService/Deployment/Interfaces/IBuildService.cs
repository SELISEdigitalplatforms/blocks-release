using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Entities;
namespace Devops.DomainService.Deployment.Interfaces;

public interface IBuildService
{
    public Task<BuildResponse> Build(BuildRequest request, Repo? repo);
    public Task<BuildResponse> ManualBuild(RepoBuildRequest request);
    /// <summary>The repository's static site / container choice, and whether it can still be changed.</summary>
    public DeployTargetInfo GetDeployTarget(Repo repo);
    public Task<BuildResponse> HandleWebhookEventAsync(string eventType, string rawJson, string tenantId);
    public Task<BaseApiResponse> UpdateRepoDomain(RepoDomainUpdateRequest request);
}