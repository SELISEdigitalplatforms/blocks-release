using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Validators;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using XUnitTest.TestDoubles;
using Devops.DomainService.VersionControlSystems.Interfaces;
using Devops.DomainService.VersionControlSystems.Models.Dtos;
using FluentAssertions;
using Moq;
using ReleaseDriver;
using Xunit;
using DomainResponse = Devops.DomainService.Shared.Entities.BaseApiResponse;

namespace XUnitTest.Driver
{
    /// <summary>
    /// H13: the driver hands blocks-os exactly the body blocks-release's own AuthController
    /// returns, so the token-store messages and error keys reach blocks-os unchanged.
    /// </summary>
    public class ReleaseDriverServiceTests
    {
        private readonly Mock<IAuthService> _auth = new();
        private readonly Mock<IBuildService> _builds = new();
        private readonly Mock<IRepoCustomDomainService> _customDomains = new();
        private readonly Mock<IRepoRepository> _repos = new();
        private readonly Mock<IVersionControlService> _github = new();
        private readonly ListLogger<ReleaseDriverService> _logger = new();

        private ReleaseDriverService CreateDriver() =>
            new(_auth.Object, _repos.Object, _github.Object,
                _builds.Object, null!, _customDomains.Object, _logger);

        [Fact]
        public async Task GetBranchesAsyncReturnsTheBranchesOfAFullRepositoryName()
        {
            var branches = new List<Branch> { new() { name = "main" } };
            _github.Setup(g => g.GetBranches("org/repo")).ReturnsAsync(branches);

            var result = await CreateDriver().GetBranchesAsync("org/repo");

            result.IsSuccess.Should().BeTrue();
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Data.Should().BeSameAs(branches);
        }

        [Fact]
        public async Task GetBranchesAsyncRefusesAnythingElseAndSaysWhy()
        {
            var result = await CreateDriver().GetBranchesAsync("org/repo/tags");

            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().Be("repo must be the full repository name, owner/name.");
            _github.Verify(g => g.GetBranches(It.IsAny<string>()), Times.Never);
        }

        public static TheoryData<string, string> TokenStoreBodies() => new()
        {
            { "Could not validate your GitHub connection. Please try again later.", "TokenStore" },
            { "This operation is not possible right now. Please try again later.", "TokenStore" },
            { "Your GitHub authorization is no longer valid. Please re-authenticate.", "Authorization" },
        };

        private static DomainResponse Body(string message, string key) => new()
        {
            IsSuccess = false,
            StatusCode = HttpStatusCode.BadRequest,
            Message = message,
            Errors = new Dictionary<string, string> { [key] = message }
        };

        private static void ShouldMatch(BaseApiResponse actual, DomainResponse expected)
        {
            actual.IsSuccess.Should().Be(expected.IsSuccess);
            actual.StatusCode.Should().Be(expected.StatusCode);
            actual.Message.Should().Be(expected.Message);
            actual.Errors.Should().BeEquivalentTo(expected.Errors);
        }

        [Theory]
        [MemberData(nameof(TokenStoreBodies))]
        public async Task IsAuthorizeAsyncPassesTheBodyThroughUnchanged(string message, string errorKey)
        {
            var body = Body(message, errorKey);
            _auth.Setup(a => a.isAuthorized()).ReturnsAsync(body);

            ShouldMatch(await CreateDriver().IsAuthorizeAsync(), body);
        }

        [Fact]
        public async Task GetAccessTokenAsyncPassesTheBodyThroughUnchanged()
        {
            var body = Body("This operation is not possible right now. Please try again later.", "TokenStore");
            _auth.Setup(a => a.GetAccessToken("code")).ReturnsAsync(body);

            ShouldMatch(await CreateDriver().GetAccessTokenAsync("code"), body);
        }

        [Fact]
        public async Task RemoveAuthorizationAsyncPassesTheBodyThroughUnchanged()
        {
            var body = Body("Authorization removal failed.", "Authorization");
            _auth.Setup(a => a.RevokeOauthAccess()).ReturnsAsync(body);

            ShouldMatch(await CreateDriver().RemoveAuthorizationAsync(), body);
        }

        [Fact]
        public async Task SuccessBodiesPassThroughUnchanged()
        {
            var ok = new DomainResponse { IsSuccess = true, StatusCode = HttpStatusCode.OK };
            _auth.Setup(a => a.isAuthorized()).ReturnsAsync(ok);
            _auth.Setup(a => a.GetAccessToken("code")).ReturnsAsync(ok);
            _auth.Setup(a => a.RevokeOauthAccess()).ReturnsAsync(ok);
            var driver = CreateDriver();

            ShouldMatch(await driver.IsAuthorizeAsync(), ok);
            ShouldMatch(await driver.GetAccessTokenAsync("code"), ok);
            ShouldMatch(await driver.RemoveAuthorizationAsync(), ok);
        }

        // ---- UpdateRepoDomainAsync ----

        [Fact]
        public async Task UpdateRepoDomainAsync_MapsTheRefusalWithErrorsKeyedByHost()
        {
            var request = new RepoDomainUpdateRequest
            {
                ProjectEnv = "prod",
                repoWithDomains = [new() { RepoId = "r1", CustomDeploymentDomains = ["https://app.selise.club", "new.example.org"] }]
            };
            var body = new DomainResponse
            {
                IsSuccess = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "Custom domains not saved.",
                Errors = new Dictionary<string, string>
                {
                    ["new.example.org"] = "new.example.org isn't a verified domain of this project. Add and verify it in Domains first.",
                    ["app.selise.club"] = "app.selise.club is already used by another repository. Remove it there first."
                }
            };
            _builds.Setup(b => b.UpdateRepoDomain(request)).ReturnsAsync(body);

            ShouldMatch(await CreateDriver().UpdateRepoDomainAsync(request), body);
        }

        [Fact]
        public async Task UpdateRepoDomainAsync_MapsTheSuccess()
        {
            var body = new DomainResponse { IsSuccess = true, StatusCode = HttpStatusCode.OK, Message = "Modified: 1 repository custom domains" };
            _builds.Setup(b => b.UpdateRepoDomain(It.IsAny<RepoDomainUpdateRequest>())).ReturnsAsync(body);

            var result = await CreateDriver().UpdateRepoDomainAsync(new RepoDomainUpdateRequest());

            result.IsSuccess.Should().BeTrue();
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Message.Should().Be("Modified: 1 repository custom domains");
        }

        // ---- GetCustomDomainUsageAsync (spec §6.2) ----

        [Theory]
        [InlineData(null, "app.example.com")]
        [InlineData("", "app.example.com")]
        [InlineData("  ", "app.example.com")]
        [InlineData("P", null)]
        [InlineData("P", "")]
        [InlineData("P", "   ")]
        [InlineData("P", "a.example.com,b.example.com")]
        [InlineData("P", "localhost")]
        [InlineData("P", "*.example.com")]
        [InlineData("P", "app.example.com:8080")]
        public async Task GetCustomDomainUsageAsync_BlankProjectOrInvalidDomain_Is400(string projectId, string domain)
        {
            var result = await CreateDriver().GetCustomDomainUsageAsync(projectId, domain);

            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().Be("A project id and a valid domain are required.");
            result.Data.Should().BeNull();
            _customDomains.Verify(c => c.GetUsageAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        // H11, example 16: the domain is normalized before the lookup.
        [Fact]
        public async Task GetCustomDomainUsageAsync_InUse_Is200WithTheRepository()
        {
            _customDomains.Setup(c => c.GetUsageAsync("P", "app.townsquare11.com"))
                .ReturnsAsync(new RepoCustomDomainUsage(true, "R1", "org/app"));

            var result = await CreateDriver().GetCustomDomainUsageAsync(" P ", "https://APP.townsquare11.com/");

            result.IsSuccess.Should().BeTrue();
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Data.Should().BeOfType<CustomDomainUsage>()
                .Which.Should().BeEquivalentTo(new CustomDomainUsage { InUse = true, RepoId = "R1", RepoName = "org/app" });
        }

        // H12, example 17.
        [Fact]
        public async Task GetCustomDomainUsageAsync_NotInUse_Is200WithInUseFalse()
        {
            _customDomains.Setup(c => c.GetUsageAsync("P", "app.townsquare11.com")).ReturnsAsync(RepoCustomDomainUsage.NotInUse);

            var result = await CreateDriver().GetCustomDomainUsageAsync("P", "app.townsquare11.com");

            result.IsSuccess.Should().BeTrue();
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Data.Should().BeOfType<CustomDomainUsage>()
                .Which.Should().BeEquivalentTo(new CustomDomainUsage { InUse = false, RepoId = null, RepoName = null });
        }

        // C16: 500 with the fixed message; the exception is logged, never returned.
        [Fact]
        public async Task GetCustomDomainUsageAsync_DatabaseError_Is500WithoutTheExceptionText()
        {
            _customDomains.Setup(c => c.GetUsageAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new MongoDB.Driver.MongoException("connection to db-secret-host:27017 refused"));

            var result = await CreateDriver().GetCustomDomainUsageAsync("P", "app.example.com");

            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            result.Message.Should().Be("Couldn't check whether a repository uses this domain.");
            result.Message.Should().NotContain("db-secret-host");
            result.Data.Should().BeNull();
            result.Errors.Should().BeNullOrEmpty();
            _logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception is MongoDB.Driver.MongoException
                                                      && e.Message.Contains("P"));
        }

        // H11/H12/C17 end to end through the real lookup service: only project P's rows and repositories are read,
        // archived repositories (GetRepo null) and dropped hosts never count, one row query, one read per repository.
        [Fact]
        public async Task GetCustomDomainUsageAsync_ThroughTheRealService_SkipsArchivedAndDroppedRepos()
        {
            var rows = new List<RepoCustomDomain>
            {
                new() { ItemId = "1", ProjectId = "P", RepoId = "archived", CustomDeploymentDomain = "https://app.example.com" },
                new() { ItemId = "2", ProjectId = "P", RepoId = "dropped", CustomDeploymentDomain = "app.example.com" },
                new() { ItemId = "3", ProjectId = "P", RepoId = "R1", CustomDeploymentDomain = "HTTPS://App.Example.com/" },
            };
            _repos.Setup(r => r.FindRepoCustomDomainsByHostAsync("P", "app.example.com")).ReturnsAsync(rows);
            _repos.Setup(r => r.GetRepo("archived", "P")).ReturnsAsync((Repo)null);
            _repos.Setup(r => r.GetRepo("dropped", "P")).ReturnsAsync(new Repo { ItemId = "dropped", CustomDeploymentUrls = ["https://other.example.com"] });
            _repos.Setup(r => r.GetRepo("R1", "P")).ReturnsAsync(new Repo { ItemId = "R1", RepoName = "org/app", CustomDeploymentUrl = "https://app.example.com" });
            var service = new RepoCustomDomainService(new RepoDomainUpdateValidator(new ConfigurationBuilder().Build()), _repos.Object,
                Mock.Of<ITenantLookupRepository>(MockBehavior.Strict), new ListLogger<RepoCustomDomainService>());
            var driver = new ReleaseDriverService(_auth.Object, _repos.Object, Mock.Of<IVersionControlService>(), _builds.Object, null!, service, _logger);

            var result = await driver.GetCustomDomainUsageAsync("P", "https://app.example.com");

            result.Data.Should().BeEquivalentTo(new CustomDomainUsage { InUse = true, RepoId = "R1", RepoName = "org/app" });
            _repos.Verify(r => r.FindRepoCustomDomainsByHostAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            _repos.Verify(r => r.GetRepo(It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(3));
            _repos.Verify(r => r.GetRepo(It.IsAny<string>(), It.Is<string>(p => p != "P")), Times.Never);
        }
    }
}
