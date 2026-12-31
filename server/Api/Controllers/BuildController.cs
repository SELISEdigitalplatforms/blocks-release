using Blocks.Genesis.Entities.Release;
using System.Net;
using Blocks.Genesis;
using Devops.DomainService.DataGatewayDeployment.Services;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.VersionControlSystems.Services;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

[ApiController]
[Route("[controller]")]
public class BuildController : ControllerBase
{
    // repo-details paging defaults. These are the controller's contract (H2); the hard
    // bounds that keep the query safe live in the repository.
    private const int DefaultPageNumber = 1;
    private const int DefaultPageSize = 30;
    public const string RepoNotFoundCode = "NOT_FOUND";
    public const string RepoNotFoundMessage = "Repository not found";

    private readonly BuildService _buildService;
    private readonly IBuildRepository _buildRepository;
    private readonly IRepoRepository _repoRepository;
    private readonly TestReportService _testReportService;
    private readonly IDataGatewayDeploymentService _dataGatewayDeploymentService;
    public BuildController(BuildService buildService, 
                           IBuildRepository buildRepository,
                           IRepoRepository repoRepository,
                           TestReportService testReportService,
                           IDataGatewayDeploymentService dataGatewayDeploymentService)
    {
        _buildService = buildService;
        _buildRepository = buildRepository;
        _testReportService = testReportService;
        _repoRepository = repoRepository;
        _dataGatewayDeploymentService = dataGatewayDeploymentService;
    }

    [HttpGet]
    [ProtectedEndPoint("blocks-release::build::details")]
    public async Task<IActionResult> GetById([FromQuery] string buildId)
    {
        var builds = await _buildService.GetBuildWithRepo(buildId);
        if(builds != null)
        {
            return Ok(new BaseApiResponse()
            {
                Data = builds,
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK
            });
        }
        return BadRequest(new BaseApiResponse()
        {
            IsSuccess = false,
            Message = "Failed to get builds.",
        });
    }

    [HttpGet("repos-list")]
    [ProtectedEndPoint("blocks-release::build::repos-list")]
    public async Task<IActionResult> GetReposList()
    {
        var repoList = await _repoRepository.GetRepos();
        if (repoList != null)
        {
            return Ok(new BaseApiResponse()
            {
                Data = repoList,
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK
            });
        }

        return BadRequest(new BaseApiResponse()
        {
            IsSuccess = false,
            Message = "Failed to get repos.",
        });
    }

    [HttpGet("repo-details")]
    [ProtectedEndPoint("blocks-release::build::repo-details")]
    public async Task<IActionResult> GetRepoDetails(
        [FromQuery] string RepoId,
        [FromQuery] string? branch = null,
        [FromQuery] int pageNumber = DefaultPageNumber,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        try
        {
            // The repo is resolved first: when it does not exist the contract is an empty
            // build array, so querying builds beforehand was both wasted work and the reason
            // the not-found body could carry builds in it.
            var repo = await _repoRepository.GetRepoForView(RepoId);
            if (repo is null)
            {
                // Built explicitly rather than as a BaseApiResponse: the inherited Errors
                // property is an IDictionary<string, string>, and the contract for this
                // endpoint calls for an array of { code, message }. The five envelope keys
                // are reproduced exactly so the shape the client sees is unchanged.
                return BadRequest(new
                {
                    Data = new
                    {
                        Repo = (Repo?)null,
                        Build = Array.Empty<Build>(),
                        TotalCount = 0L
                    },
                    Errors = new[]
                    {
                        new { Code = RepoNotFoundCode, Message = RepoNotFoundMessage }
                    },
                    IsSuccess = false,
                    Message = RepoNotFoundMessage,
                    StatusCode = (int)HttpStatusCode.BadRequest
                });
            }

            var repoBuildList = await _repoRepository.GetRepoBuildList(
                RepoId,
                branch,
                pageNumber,
                pageSize);

            // The page alone cannot tell a client how many pages follow it - a full page is
            // indistinguishable from the last one - so the total travels with it.
            var totalCount = await _repoRepository.GetRepoBuildCount(RepoId, branch);

            return Ok(new BaseApiResponse()
            {
                Data = new {
                    Repo = repo,
                    Build = repoBuildList,
                    TotalCount = totalCount,
                    DeployTarget = _buildService.GetDeployTarget(repo)
                },
                IsSuccess = true,
                StatusCode = HttpStatusCode.OK
            });
            
        }
        catch (Exception ex) 
        {
            return BadRequest(new BaseApiResponse()
            {
                IsSuccess = false,
                Message = ex.Message,
            });
        }
    }

    [HttpPost("repo-update")]
    [ProtectedEndPoint("blocks-release::build::repo-domain-update")]
    public async Task<BaseApiResponse> RepoDomainUpdateRequest([FromBody] RepoDomainUpdateRequest request)
    {
        var response = await _buildService.UpdateRepoDomain(request);
        // Refused by the project's plan (billing): 403; every other answer keeps its 200 envelope.
        if (response?.StatusCode == HttpStatusCode.Forbidden && HttpContext is not null)
            HttpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
        return response;

    }

    [HttpPost("run-build")]
    [ProtectedEndPoint("blocks-release::build::run-build")]
    public async Task<IActionResult> RunBuild([FromBody] RepoBuildRequest request)
    {
        if (string.IsNullOrEmpty(request.RepoId))
            return BadRequest(new BaseApiResponse()
            {
                IsSuccess = false,
                StatusCode= HttpStatusCode.BadRequest,
                Message = "Repo id is required"
            });
        var response = await _buildService.RunBuild(request);
        if (response.StatusCode == HttpStatusCode.OK) return Ok(response);
        // Refused by the project's plan (billing): 403 with errors.billing and the billing object.
        if (response.StatusCode == HttpStatusCode.Forbidden) return StatusCode(StatusCodes.Status403Forbidden, response);
        return BadRequest(response);
    }

    [HttpPost("manual")]
    [ProtectedEndPoint("blocks-release::build::manual-build")]
    public async Task<ActionResult<BuildResponse>> ManualBuild([FromBody] RepoBuildRequest request)
    {
        if (string.IsNullOrEmpty(request.RepoId))
        {
            return BadRequest(new BaseApiResponse()
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "Repo id is required"
            });
        }
        var response = await _buildService.ManualBuild(request);
        if (response.StatusCode == HttpStatusCode.OK) return Ok(response);
        // Refused by the project's plan (billing): 403 with errors.billing and the billing object.
        if (response.StatusCode == HttpStatusCode.Forbidden) return StatusCode(StatusCodes.Status403Forbidden, response);
        return BadRequest(response);

    }

    [HttpPost("repo-settings-update")]
    [ProtectedEndPoint("blocks-release::build::repo-settings-update")]
    public async Task<IActionResult> RepoSettingsUpdate([FromBody] RepoUpdateRequest request)
    {
        var response =  await _buildService.UpdateRepo(request);
        if (response.IsSuccess) return Ok(response);
        return BadRequest(response);
    }

    [HttpGet("settings")]
    [ProtectedEndPoint("blocks-release::build::hosting-providers")]
    public async Task<IActionResult> GetHostingProviders()
    {
        List<HostingProvider> providers = await _buildRepository.GetHostingProviders();

        return Ok(new HostingProvidersResponse()
        {
            IsSuccess = true,
            Data = providers,
            StatusCode = HttpStatusCode.OK
        });
    }
    
    [HttpDelete("deployment")]
    [ProtectedEndPoint("blocks-release::build::delete-deployment")]
    public async Task<IActionResult> DeleteDeployment([FromQuery] string repoId)
    {
        var response = await _buildService.DeleteDeployment(repoId);

        if (response.StatusCode == HttpStatusCode.OK) return Ok(response);
        if (response.StatusCode == HttpStatusCode.NotFound) return NotFound(response);
        return BadRequest(response);
    }

    [HttpGet("reports")]
    [ProtectedEndPoint("blocks-release::build::reports")]
    public async Task<IActionResult> GetReports([FromQuery] string buildId, string type)
    {
        var result = await _testReportService.GetReport(buildId, type);
        return Ok(new BaseApiResponse()
        {
            IsSuccess = true,
            StatusCode= HttpStatusCode.OK,
            Data = result
        });
    }


}
