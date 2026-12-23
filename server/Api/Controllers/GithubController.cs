using Blocks.Genesis.Entities.Release;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Shared.Interfaces;
using Devops.DomainService.VersionControlSystems.Interfaces;
using Devops.DomainService.VersionControlSystems.Models;
using Devops.DomainService.VersionControlSystems.Models.Request;
using Devops.DomainService.VersionControlSystems.Models.Response;
using Devops.DomainService.VersionControlSystems.Services;
using Microsoft.AspNetCore.Mvc;
namespace Api.Controllers;

[ApiController]
[Route("[controller]")]
public class GithubController: ControllerBase
{
    private readonly ILogger<GithubController> _logger;
    private readonly IVersionControlService _githubService;
    private readonly IRepoRepository _repoRepository;
    private readonly IGithubWebhookService _webhoookService;
    private readonly IBuildService _buildService;
    private readonly IConfiguration _config;
    private readonly string _secret; 
    public GithubController(IConfiguration config,
                            ILogger<GithubController> logger, 
                            IVersionControlService githubService,
                            IGithubWebhookService webhoookService, 
                            IRepoRepository repoRepository, 
                            IBuildService buildService, 
                            ICloudBuildSecret cloudBuildSecret)
    {
        _logger = logger;
        _githubService = githubService;
        _webhoookService = webhoookService;
        _config = config;
        _buildService = buildService;
        _repoRepository = repoRepository;
        _secret = cloudBuildSecret.GithubWebhookSecret;
    }

    [HttpGet("user")]
    [ProtectedEndPoint("blocks-release::github::user")]
    public async Task<ActionResult> GetUser()
    {
        var user = await _githubService.GetUser();
        if(user!=null)
            return Ok(user);
        return BadRequest("User not found");
    }

    [HttpGet("repos")]
    [ProtectedEndPoint("blocks-release::github::repos")]
    public async Task<ActionResult> GetRepos([FromQuery] string? Search, [FromQuery] int PageNumber = 1, [FromQuery] int PageSize = 30)
    {

        SearchRepositoryListRequest request = new SearchRepositoryListRequest()
        {
            Search = Search,
            PageNumber = PageNumber,
            PageSize = PageSize
        };

        var result = await _githubService.SearchUserRepositories(request);
        // Null when the caller has not connected GitHub. Answer the 404 GetCredential gives, so the
        // CLI (`blocks release git repos`) can tell "connect GitHub" from a failure, instead of a
        // NullReferenceException 500 (Rollbar #750/#2053).
        if (result is null)
        {
            return NotFound(GithubNotConnected());
        }

        if (result.StatusCode == HttpStatusCode.OK)
        {
            return Ok(result);
        }
        return BadRequest(result);
    }
    
    [HttpGet("branches")]
    [ProtectedEndPoint("blocks-release::github::branches")]
    public async Task<ActionResult> GetBranches([FromQuery] string repo)
    {
        if (!GithubRepoName.IsValid(repo))
            return BadRequest(GithubRepoName.InvalidMessage);

        var branches = await _githubService.GetBranches(repo);
        if(branches!=null)
            return Ok(branches);
        return BadRequest("failed to get branches");
    }

    [HttpGet("GithubBranchExists")]
    [ProtectedEndPoint("blocks-release::github::branch-exists")]
    public async Task<ActionResult> GithubBranchExists([FromQuery] string repoId)
    {
        Repo repo = await _repoRepository.GetRepo(repoId);
        if (repo is null)
        {
            return Ok(
            new BaseApiResponse()
            {
                Message = "Repository not found.",
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest
            });
        }
        var (result, errorMessage) = await _githubService.GetRepoBranchByName(repo.RepoName, repo.Branch);
        return Ok(
            new BaseApiResponse()
            {
                IsSuccess = result,
                Message = errorMessage,
                StatusCode = HttpStatusCode.OK
            });
    }

    /// <summary>
    /// The calling user's git credential for HTTPS push/fetch — what
    /// `blocks git push` and Studio's post-run push authenticate with.
    /// 404 when GitHub isn't connected, so the CLI can distinguish "connect
    /// GitHub" from a genuine failure. Never logged; the body is the token.
    /// </summary>
    [HttpGet("credential")]
    [ProtectedEndPoint("blocks-release::github::credential")]
    public async Task<ActionResult> GetCredential()
    {
        var credential = await _githubService.GetPushCredential();
        if (credential is null)
        {
            return NotFound(GithubNotConnected());
        }

        return Ok(credential);
    }

    private static BaseApiResponse GithubNotConnected() => new()
    {
        IsSuccess = false,
        Message = "GitHub is not connected for this user, or the connection is no longer valid.",
        StatusCode = HttpStatusCode.NotFound,
    };

    /// <summary>Creates a GitHub repository for a project that has none yet — see <see cref="CreateRepositoryRequest"/>.</summary>
    [HttpPost("repos")]
    [ProtectedEndPoint("blocks-release::github::create-repo")]
    public async Task<ActionResult> CreateRepo([FromBody] CreateRepositoryRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest(new BaseApiResponse { IsSuccess = false, Message = "A repository name is required.", StatusCode = HttpStatusCode.BadRequest });
        }

        var (repo, error) = await _githubService.CreateRepository(request);
        if (repo is null)
        {
            return BadRequest(new BaseApiResponse { IsSuccess = false, Message = error, StatusCode = HttpStatusCode.BadRequest });
        }

        return Ok(new BaseApiResponse { IsSuccess = true, Data = repo, StatusCode = HttpStatusCode.OK });
    }

    [HttpPost("webhook")]
    public async Task<ActionResult> Webhook([FromQuery(Name = "x-blocks-key")] string tenantId)
    {
        //https://docs.github.com/en/webhooks/using-webhooks/handling-webhook-deliveries
        HttpContext.Request.EnableBuffering();
        var body = await new StreamReader(HttpContext.Request.Body, leaveOpen: true).ReadToEndAsync();
        HttpContext.Request.Body.Position = 0;          // rewind for any later readers

        // 1️⃣  Validate signature ---------------------------------------------------
        var theirSig = HttpContext.Request.Headers["X-Hub-Signature-256"].ToString();
        if (string.IsNullOrWhiteSpace(theirSig))
            return BadRequest("Missing X‑Hub‑Signature‑256 header");

        var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_secret));
        var hash  = hmac.ComputeHash(Encoding.UTF8.GetBytes(body));
        var oursSig = "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(oursSig), Encoding.ASCII.GetBytes(theirSig)))
            return Unauthorized("Invalid webhook signature.");


        // 2️⃣  Work out which event this is ----------------------------------------
        var eventType = HttpContext.Request.Headers["X-GitHub-Event"].ToString();

        // Always acknowledge *quickly*
        // (GitHub considers any non‑2xx within 10 s a failure)
        // JS sample returns 202; we’ll do the same
        var result = await _buildService.HandleWebhookEventAsync(eventType,body, tenantId);
        return Ok(result);
    }

    [HttpGet("CreateWebhook")]
    [ProtectedEndPoint("blocks-release::github::create-webhook")]
    public async Task<ActionResult> CreateWebhook([FromQuery] string RepoId)
    {
        var repo = await _repoRepository.GetRepo(RepoId);
        if (repo is null)
        {
            return BadRequest(new BaseApiResponse()
            {
                Message = "Repository not found.",
                IsSuccess = false
            });
        }
        var result = await _webhoookService.CreateWebhook(repo);
        if (result is not null)
        {
            return Ok(new BaseApiResponse()
            {
                IsSuccess = true,
                Message = "Successfully created webhook."
            }); ;
        }
        return BadRequest(new BaseApiResponse()
        {
            Message = "Failed to create webhook",
            IsSuccess = false
        });
    }
}

