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
        private const string RepoId = "3F2504E0-4F89-41D3-9A0C-0305E82C3301";

        private static string Build(bool blob, string domain = "https://app.example.com") => JsonConvert.SerializeObject(
            PipelineRunSettings.fromYamlFile(CloudBuildConstants.YAML_PATH)
                .setDomain(domain, "").setBlobDeploy(blob, RepoId).build());

        [Fact]
        public void Off_LeavesNoTraceOfBlob()
        {
            Build(false).Should().NotContain("deployTarget").And.NotContain("blob-container").And.NotContain(PipeLineTaskConstants.BlobPublishTask);
        }

        [Fact]
        public void On_AddsParamAndServiceAccount()
        {
            var json = Build(true);
            json.Should().Contain("{\"name\":\"deployTarget\",\"value\":\"blob\"}")
                .And.Contain("\"pipelineTaskName\":\"release-static-publish\",\"taskServiceAccountName\":\"release-static-publisher\"");
        }

        [Theory]
        [InlineData("https://app.example.com")]
        [InlineData("https://other.example.com")]
        public void On_NamesTheContainerAfterTheRepo_WhateverTheDomain(string domain)
        {
            Build(true, domain).Should()
                .Contain("{\"name\":\"blob-container\",\"value\":\"3f2504e0-4f89-41d3-9a0c-0305e82c3301\"}");
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ")]
        [InlineData("ab")]
        [InlineData("$web")]
        [InlineData("a--b")]
        [InlineData("-abc")]
        [InlineData("app.example.com")]
        public void On_RefusesAnInvalidContainerName(string? container)
        {
            var settings = PipelineRunSettings.fromYamlFile(CloudBuildConstants.YAML_PATH);
            settings.Invoking(s => s.setBlobDeploy(true, container)).Should().Throw<ArgumentException>();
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
