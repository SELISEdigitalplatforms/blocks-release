using Devops.DomainService.VersionControlSystems.Models;
using FluentAssertions;
using Xunit;

namespace XUnitTest.Devops.VersionControlSystems
{
    public class GithubRepoNameTests
    {
        [Theory]
        [InlineData("octo/my-app")]
        [InlineData("other-account/my-app")]
        [InlineData("SELISEdigitalplatforms/blocks-os")]
        [InlineData("octo_corp/My.App_2")]
        [InlineData("octo/.github")]
        [InlineData("octo/a..b")]
        public void IsValid_FullName_ReturnsTrue(string repo) =>
            GithubRepoName.IsValid(repo).Should().BeTrue();

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("my-app")]
        [InlineData("/my-app")]
        [InlineData("octo/")]
        [InlineData("octo/my-app/")]
        [InlineData("octo//my-app")]
        [InlineData("octo/my-app/tags")]
        [InlineData("octo/my-app?x")]
        [InlineData("octo/my-app#x")]
        [InlineData("octo/my-app%2Ftags")]
        [InlineData("octo\\my-app")]
        [InlineData("octo/my app")]
        [InlineData("octo/my-app\n")]
        [InlineData("octo/m\u00fd-app")]
        [InlineData("../..")]
        [InlineData("octo/..")]
        [InlineData("./my-app")]
        [InlineData("https://github.com/octo/my-app")]
        public void IsValid_AnythingElse_ReturnsFalse(string repo) =>
            GithubRepoName.IsValid(repo).Should().BeFalse();
    }
}
