using Blocks.Genesis.Entities.Release;
using System.Net;
using Blocks.Genesis;
using Microsoft.Extensions.Logging;

using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.VersionControlSystems.Interfaces;

namespace Devops.DomainService.Deployment.Services;

public class VcsRepositoryService
{
    private readonly ILogger<VcsRepositoryService> _logger;
    private readonly IBuildRepository _buildRepository;
    private readonly IRepoRepository _repoRepository;
    
    public VcsRepositoryService(
                        ILogger<VcsRepositoryService> logger,
                        IBuildRepository buildRepository,
                        IRepoRepository repoRepository)
    {
        _logger = logger;
        _buildRepository = buildRepository;
        _repoRepository = repoRepository;
    }

    
    public async Task<Build?> GetBuildWithRepo(string buildId)
    {
        var builds = await _buildRepository.GetBuild(buildId);
        if (builds != null)
            return builds;
        return null;
    }

    public async Task<IReadOnlyList<RepoWithBuildsResponse>> GetRepos(string projectId)
    {
        var result = _repoRepository.GetReposWithBuildsAsync(projectId);
        return await result;
    }


    public async Task<BaseApiResponse> UpdateRepo(RepoUpdateRequest request)
    {
        try
        {
            Repo repo = await _repoRepository.GetRepo(request.RepoId);
            if (repo != null)
            {
                if (!string.IsNullOrWhiteSpace(request.HostingProviderId) && !string.IsNullOrWhiteSpace(request.RegionId) && !string.IsNullOrWhiteSpace(request.MachineConfigId))
                    request.deploySettings = await _repoRepository.GetDeploySettings(request.HostingProviderId, request.RegionId, request.MachineConfigId);

                if (!string.IsNullOrWhiteSpace(request.DeploymentType))
                {
                    if (string.Equals(request.DeploymentType, RepoDeploymentType.Auto, StringComparison.OrdinalIgnoreCase))
                    {
                        request.DeploymentType = RepoDeploymentType.Auto;
                    }
                    else
                    {
                        request.DeploymentType = RepoDeploymentType.Manual;
                    }

                    if (repo.DeploymentType != request.DeploymentType)
                    {

                    }
                }
                
                var result = await _repoRepository.UpdateRepo(request);
                if (result)
                {
                    return new BaseApiResponse()
                    {
                        IsSuccess = true,
                        Message = "Repository updated successfully.",
                        StatusCode = HttpStatusCode.OK
                    };
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to update repository for {ex.Message}");
            return new BaseApiResponse()
            {
                IsSuccess = false,
                Message = $"Failed to update repository {ex.Message}",
                StatusCode = HttpStatusCode.OK
            };
        }


        return new BaseApiResponse()
        {
            IsSuccess = false,
            Message = "Repository not found.",
            StatusCode = HttpStatusCode.BadRequest
        };
    }

}
