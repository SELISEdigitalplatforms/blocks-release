using Blocks.Genesis.Entities.Release;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Deployment.Models.Response;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Shared.Models;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using FluentAssertions;

namespace XUnitTest.Devops.Deployment
{
    public class VcsRepositoryServiceTests : IDisposable
    {
        private readonly Mock<IBuildRepository> _buildRepo = new();
        private readonly Mock<IRepoRepository> _repoRepo = new();

        public VcsRepositoryServiceTests()
        {
            BlocksContext.SetContext(BlocksContext.Create(
                "tenant-vcs", new[] { "role" }, "user-1", true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", "tenant-vcs"));
        }

        public void Dispose() => BlocksContext.ClearContext();

        private VcsRepositoryService CreateService() =>
            new(new Mock<ILogger<VcsRepositoryService>>().Object, _buildRepo.Object, _repoRepo.Object);

        // ---- GetBuildWithRepo ----

        [Fact]
        public async Task GetBuildWithRepo_Found_ReturnsBuild()
        {
            _buildRepo.Setup(b => b.GetBuild("bid")).ReturnsAsync(new Build { RepoName = "r" });
            (await CreateService().GetBuildWithRepo("bid")).Should().NotBeNull();
        }

        [Fact]
        public async Task GetBuildWithRepo_NotFound_ReturnsNull()
        {
            _buildRepo.Setup(b => b.GetBuild("bid")).ReturnsAsync((Build)null);
            (await CreateService().GetBuildWithRepo("bid")).Should().BeNull();
        }

        // ---- GetRepos ----

        [Fact]
        public async Task GetRepos_ReturnsList()
        {
            var repos = new List<RepoWithBuildsResponse> { new() };
            _repoRepo.Setup(r => r.GetReposWithBuildsAsync("p")).ReturnsAsync(repos);
            (await CreateService().GetRepos("p")).Should().HaveCount(1);
        }

        // ---- UpdateRepo ----

        [Fact]
        public async Task UpdateRepo_RepoNotFound_ReturnsBadRequest()
        {
            _repoRepo.Setup(r => r.GetRepo("id")).ReturnsAsync((Repo)null);
            var result = await CreateService().UpdateRepo(new RepoUpdateRequest { RepoId = "id" });
            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Fact]
        public async Task UpdateRepo_Success_ReturnsOk()
        {
            _repoRepo.Setup(r => r.GetRepo("id")).ReturnsAsync(new Repo { DeploymentType = "Manual" });
            _repoRepo.Setup(r => r.UpdateRepo(It.IsAny<RepoUpdateRequest>())).ReturnsAsync(true);
            var result = await CreateService().UpdateRepo(new RepoUpdateRequest { RepoId = "id" });
            result.IsSuccess.Should().BeTrue();
            result.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task UpdateRepo_WithDeploySettingsAndAutoType_ResolvesSettings()
        {
            _repoRepo.Setup(r => r.GetRepo("id")).ReturnsAsync(new Repo { DeploymentType = "Manual" });
            _repoRepo.Setup(r => r.GetDeploySettings("h", "reg", "m")).ReturnsAsync(new DeploySettings());
            _repoRepo.Setup(r => r.UpdateRepo(It.IsAny<RepoUpdateRequest>())).ReturnsAsync(true);
            var request = new RepoUpdateRequest { RepoId = "id", HostingProviderId = "h", RegionId = "reg", MachineConfigId = "m", DeploymentType = "Auto" };
            var result = await CreateService().UpdateRepo(request);
            result.IsSuccess.Should().BeTrue();
            request.DeploymentType.Should().Be("Auto");
            _repoRepo.Verify(r => r.GetDeploySettings("h", "reg", "m"), Times.Once);
        }

        [Fact]
        public async Task UpdateRepo_UpdateReturnsFalse_ReturnsNotFoundFallback()
        {
            _repoRepo.Setup(r => r.GetRepo("id")).ReturnsAsync(new Repo { DeploymentType = "Manual" });
            _repoRepo.Setup(r => r.UpdateRepo(It.IsAny<RepoUpdateRequest>())).ReturnsAsync(false);
            var result = await CreateService().UpdateRepo(new RepoUpdateRequest { RepoId = "id" });
            result.IsSuccess.Should().BeFalse();
        }

        [Fact]
        public async Task UpdateRepo_Exception_ReturnsFailure()
        {
            _repoRepo.Setup(r => r.GetRepo("id")).ThrowsAsync(new InvalidOperationException("boom"));
            var result = await CreateService().UpdateRepo(new RepoUpdateRequest { RepoId = "id" });
            result.IsSuccess.Should().BeFalse();
            result.Message.Should().Contain("Failed to update repository");
        }

        // C21: the dead repo-update copy is gone; the real one lives in RepoCustomDomainService.
        [Theory]
        [InlineData("UpdateRepoDomain")]
        [InlineData("TransformToRepoCustomDomains")]
        public void TheCustomDomainCopy_IsRemoved(string member)
        {
            typeof(VcsRepositoryService).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Should().NotContain(m => m.Name == member);
        }

        [Fact]
        public void TheConstructor_TakesNoDomainValidator()
        {
            typeof(VcsRepositoryService).GetConstructors().SelectMany(c => c.GetParameters())
                .Should().NotContain(p => p.ParameterType == typeof(IValidator<RepoDomainUpdateRequest>));
        }
    }
}
