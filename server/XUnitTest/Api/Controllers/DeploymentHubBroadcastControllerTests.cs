using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Api.Controllers;
using Blocks.Genesis;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace XUnitTest.Api.Controllers
{
    public class DeploymentHubBroadcastControllerTests
    {
        private readonly Mock<IDeploymentHubService> _hub = new();

        private DeploymentHubBroadcastController CreateController(string expectedSecret)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["InternalHubSecret"] = expectedSecret })
                .Build();
            return new DeploymentHubBroadcastController(_hub.Object, config, new Mock<ILogger<DeploymentHubBroadcastController>>().Object);
        }

        private static DeploymentHubBroadcastController.BroadcastRequest RequestWithPayload()
        {
            using var doc = JsonDocument.Parse("{\"log\":\"hello\"}");
            return new DeploymentHubBroadcastController.BroadcastRequest
            {
                Payload = doc.RootElement.Clone(),
                UserIds = new List<string> { "u1" }
            };
        }

        [Fact]
        public async Task Broadcast_InvalidSecret_ReturnsUnauthorized()
        {
            var result = await CreateController("expected").Broadcast("wrong", RequestWithPayload());
            result.Should().BeOfType<UnauthorizedResult>();
        }

        [Fact]
        public async Task Broadcast_MissingSecret_ReturnsUnauthorized()
        {
            var result = await CreateController("expected").Broadcast(null, RequestWithPayload());
            result.Should().BeOfType<UnauthorizedResult>();
        }

        [Fact]
        public async Task Broadcast_NoExpectedConfigured_ReturnsUnauthorized()
        {
            var result = await CreateController("").Broadcast("anything", RequestWithPayload());
            result.Should().BeOfType<UnauthorizedResult>();
        }

        [Fact]
        public async Task Broadcast_NullPayload_ReturnsBadRequest()
        {
            var request = new DeploymentHubBroadcastController.BroadcastRequest { Payload = null };
            var result = await CreateController("secret").Broadcast("secret", request);
            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task Broadcast_PublicRootTenantId_IsNoLongerAccepted()
        {
            // The pen-test report: RootTenantId ships in every frontend bundle as x-blocks-key.
            const string rootTenantId = "d7e5554c758541db8a18694b64ef423d";
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["RootTenantId"] = rootTenantId })
                .Build();
            var controller = new DeploymentHubBroadcastController(
                _hub.Object, config, new Mock<ILogger<DeploymentHubBroadcastController>>().Object);

            var result = await controller.Broadcast(rootTenantId, RequestWithPayload());

            result.Should().BeOfType<UnauthorizedResult>();
            _hub.Verify(h => h.SendBuildLogAsync(It.IsAny<object>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
        }

        [Fact]
        public async Task Broadcast_WithoutInternalHubSecret_AcceptsTheValueDerivedFromTheServerSecret()
        {
            const string rootTenantId = "d7e5554c758541db8a18694b64ef423d";
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["RootTenantId"] = rootTenantId })
                .Build();
            var blocksSecret = Mock.Of<IBlocksSecret>(s => s.DatabaseConnectionString == "mongodb://server-only");
            var controller = new DeploymentHubBroadcastController(
                _hub.Object, config, new Mock<ILogger<DeploymentHubBroadcastController>>().Object, blocksSecret);
            var derived = DeploymentHubSecret.Resolve(config, blocksSecret);

            derived.Should().NotBe(rootTenantId);
            (await controller.Broadcast(rootTenantId, RequestWithPayload())).Should().BeOfType<UnauthorizedResult>();
            (await controller.Broadcast(derived, RequestWithPayload())).Should().BeOfType<OkResult>();
        }

        [Fact]
        public void Resolve_PrefersInternalHubSecret_AndIsNullWithoutAnySource()
        {
            var configured = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["InternalHubSecret"] = "configured" })
                .Build();
            var empty = new ConfigurationBuilder().Build();
            var blocksSecret = Mock.Of<IBlocksSecret>(s => s.DatabaseConnectionString == "mongodb://server-only");

            DeploymentHubSecret.Resolve(configured, blocksSecret).Should().Be("configured");
            DeploymentHubSecret.Resolve(empty, null).Should().BeNull();
            DeploymentHubSecret.Resolve(empty, blocksSecret)
                .Should().Be(DeploymentHubSecret.Resolve(empty, Mock.Of<IBlocksSecret>(s => s.DatabaseConnectionString == "mongodb://server-only")));
        }

        [Fact]
        public async Task Broadcast_Valid_SendsAndReturnsOk()
        {
            var result = await CreateController("secret").Broadcast("secret", RequestWithPayload());
            result.Should().BeOfType<OkResult>();
            _hub.Verify(h => h.SendBuildLogAsync(It.IsAny<object>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
        }
    }
}
