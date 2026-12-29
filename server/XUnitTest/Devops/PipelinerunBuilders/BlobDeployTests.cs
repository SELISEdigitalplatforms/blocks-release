using Devops.DomainService.Deployment.Models.Dtos;
using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.PipelinerunBuilders;
using Devops.DomainService.Shared.Utilities;
using FluentAssertions;
using Newtonsoft.Json;

namespace XUnitTest.Devops.PipelinerunBuilders
{
    public class BlobDeployTests
    {
        private static string Build(bool blob) => JsonConvert.SerializeObject(
            PipelineRunSettings.fromYamlFile(CloudBuildConstants.YAML_PATH).setBlobDeploy(blob).build());

        [Fact]
        public void Off_LeavesNoTraceOfBlob()
        {
            Build(false).Should().NotContain("deployTarget").And.NotContain(PipeLineTaskConstants.BlobPublishTask);
        }

        [Fact]
        public void On_AddsParamAndServiceAccount()
        {
            var json = Build(true);
            json.Should().Contain("{\"name\":\"deployTarget\",\"value\":\"blob\"}")
                .And.Contain("\"pipelineTaskName\":\"release-static-publish\",\"taskServiceAccountName\":\"release-static-publisher\"");
        }

        [Theory]
        [InlineData("Succeeded", "Running", "Succeeded")]
        [InlineData("Failed", "Running", "Failed")]
        [InlineData("Running", "Running", "Running")]
        [InlineData("Running", "Failed", "Failed")]
        public void Outcome_FollowsThePublishTask(string publish, string run, string expected)
        {
            var logs = new Dictionary<string, TaskLogs>
            {
                ["fetch-source"] = new() { Status = "Succeeded" },
                [PipeLineTaskConstants.BlobPublishTask] = new() { Status = publish },
            };
            LogRetrievalService.ResolveDeploymentOutcome(new PipelineRunStatus { Status = run }, logs).Should().Be(expected);
        }
    }
}
