using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Validators;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Moq;

namespace XUnitTest.Devops.Validators
{
    public class BuildRequestValidatorTests
    {
        private static BuildRequest ValidRequest() => new()
        {
            repoName = "repo",
            repoUrl = "https://github.com/org/repo",
            branch = "main",
            projectName = "proj",
            deploymentUrl = "https://deploy.example.com",
            hostingProviderId = "hp1",
            regionId = "r1",
            machineConfigId = "mc1",
            deploymentType = "Auto"
        };

        [Fact]
        public void Validate_ValidRequest_Passes()
        {
            var validator = new BuildRequestValidator();

            var result = validator.Validate(ValidRequest());

            result.IsValid.Should().BeTrue();
        }

        [Fact]
        public void Validate_EmptyRepoUrl_Fails()
        {
            var validator = new BuildRequestValidator();
            var req = ValidRequest();
            req.repoUrl = "";

            var result = validator.Validate(req);

            result.IsValid.Should().BeFalse();
            result.Errors.Should().Contain(e => e.ErrorMessage == "Repository URL is required.");
        }

        [Fact]
        public void Validate_InvalidRepoUrl_Fails()
        {
            var validator = new BuildRequestValidator();
            var req = ValidRequest();
            req.repoUrl = "not a uri";

            var result = validator.Validate(req);

            result.IsValid.Should().BeFalse();
            result.Errors.Should().Contain(e => e.ErrorMessage == "Invalid repository URL.");
        }

        [Fact]
        public void Validate_MissingRequiredFields_ReportsEach()
        {
            var validator = new BuildRequestValidator();

            var result = validator.Validate(new BuildRequest());

            result.IsValid.Should().BeFalse();
            result.Errors.Should().Contain(e => e.ErrorMessage == "Branch is required.");
            result.Errors.Should().Contain(e => e.ErrorMessage == "Region ID is required.");
            result.Errors.Should().Contain(e => e.ErrorMessage == "Machine Config ID is required.");
        }

        [Fact]
        public void Validate_InvalidDeploymentUrl_Fails()
        {
            var validator = new BuildRequestValidator();
            var req = ValidRequest();
            req.deploymentUrl = "bad url";

            var result = validator.Validate(req);

            result.IsValid.Should().BeFalse();
            result.Errors.Should().Contain(e => e.ErrorMessage == "Invalid deployment URL.");
        }
    }

    /// <summary>
    /// Spec checks 1-4 (no database): R2-R4 stop the request at the first failure; D1-D3 run for every domain,
    /// and a host keeps only its first failure.
    /// </summary>
    public class RepoDomainUpdateValidatorTests
    {
        private static IConfiguration ConfigWithBlocked(params string[] blocked)
        {
            var dict = new Dictionary<string, string>();
            for (var i = 0; i < blocked.Length; i++)
            {
                dict[$"BlockedCustomDeploymentDomain:{i}"] = blocked[i];
            }
            return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        }

        private static RepoDomainUpdateValidator Validator(params string[] blocked) => new(ConfigWithBlocked(blocked));

        private static RepoDomainUpdateRequest Request(params RepoWithDomain[] entries) => new() { repoWithDomains = entries.ToList() };

        private static RepoWithDomain List(string repoId, params string[] domains) => new() { RepoId = repoId, CustomDeploymentDomains = domains.ToList() };

        private static async Task<Dictionary<string, string>> ErrorsOf(RepoDomainUpdateValidator validator, RepoDomainUpdateRequest request)
        {
            var result = await validator.ValidateAsync(request);
            return result.Errors.ToDictionary(e => e.PropertyName, e => e.ErrorMessage);
        }

        [Fact]
        public async Task Validate_ValidDomains_Passes()
        {
            var request = Request(
                new RepoWithDomain { RepoId = "1", CustomDeploymentDomain = "good.example.com" },
                List("2", "https://a.example.com", "B.example.com.", "xn--bcher-kva.example"));

            (await Validator("blocked.com").ValidateAsync(request)).IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task Validate_NullRequestList_IsR2()
        {
            (await ErrorsOf(Validator(), new RepoDomainUpdateRequest { repoWithDomains = null }))
                .Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Repo domain list is required." });
        }

        [Fact]
        public async Task Validate_EmptyDomainList_IsR2()
        {
            (await ErrorsOf(Validator(), Request()))
                .Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Repo domain list is required." });
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task Validate_EntryWithoutRepoId_IsR3(string repoId)
        {
            var request = Request(List("r1", "a.example.com"), new RepoWithDomain { RepoId = repoId, CustomDeploymentDomain = "b.example.com" });

            (await ErrorsOf(Validator(), request))
                .Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Each entry needs a repository id." });
        }

        [Fact]
        public async Task Validate_NullEntry_IsR3()
        {
            var request = new RepoDomainUpdateRequest { repoWithDomains = [List("r1", "a.example.com"), null] };

            (await ErrorsOf(Validator(), request))
                .Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Each entry needs a repository id." });
        }

        [Fact]
        public async Task Validate_RepoIdRepeated_IsR4_EvenWithSurroundingSpaces()
        {
            var request = Request(List("r1", "a.example.com"), List(" r1 ", "b.example.com"));

            (await ErrorsOf(Validator(), request))
                .Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Each repository can appear only once." });
        }

        [Fact]
        public async Task Validate_ShapeFailure_StopsBeforeTheDomainChecks()
        {
            // Both the shape and the domain are wrong: only the request-level error comes back.
            var request = Request(List("r1", "bad,domain"), List("r1", "x"));

            (await ErrorsOf(Validator(), request)).Keys.Should().Equal("repoWithDomains");
        }

        // D1, example 7: a comma would become an extra Ingress host.
        [Fact]
        public async Task Validate_CommaInADomain_IsD1_KeyedByTheValueAsSent()
        {
            (await ErrorsOf(Validator(), Request(List("r1", "a.example.com,b.example.com"))))
                .Should().Equal(new Dictionary<string, string>
                {
                    ["a.example.com,b.example.com"] = "a.example.com,b.example.com isn't a valid domain name."
                });
        }

        [Theory]
        [InlineData(" Bad Host.com ", "bad host.com")]
        [InlineData("APP.example.com:8080", "app.example.com:8080")]
        [InlineData("https://app.example.com/path", "https://app.example.com/path")]
        [InlineData("*.example.com", "*.example.com")]
        [InlineData("my_app.example.com", "my_app.example.com")]
        [InlineData("localhost", "localhost")]
        [InlineData("", "")]
        public async Task Validate_InvalidHost_IsD1_KeyedByTheTrimmedLowercasedValue(string value, string key)
        {
            (await ErrorsOf(Validator(), Request(List("r1", value))))
                .Should().Equal(new Dictionary<string, string> { [key] = $"{key} isn't a valid domain name." });
        }

        [Fact]
        public async Task Validate_NullDomainInTheList_IsD1()
        {
            var request = Request(new RepoWithDomain { RepoId = "r1", CustomDeploymentDomains = [null] });

            (await ErrorsOf(Validator(), request))
                .Should().Equal(new Dictionary<string, string> { [""] = " isn't a valid domain name." });
        }

        [Fact]
        public async Task Validate_SameHostTwiceInOneEntry_IsD2_InAnyStoredForm()
        {
            (await ErrorsOf(Validator(), Request(List("r1", "https://app.example.com", "APP.example.com."))))
                .Should().Equal(new Dictionary<string, string> { ["app.example.com"] = "app.example.com is listed more than once." });
        }

        // Example 8: two repositories claiming one host in a single request.
        [Fact]
        public async Task Validate_SameHostInTwoEntries_IsD2()
        {
            var request = Request(
                new RepoWithDomain { RepoId = "r1", CustomDeploymentDomain = "app.townsquare11.com" },
                new RepoWithDomain { RepoId = "r2", CustomDeploymentDomain = "app.townsquare11.com" });

            (await ErrorsOf(Validator(), request))
                .Should().Equal(new Dictionary<string, string> { ["app.townsquare11.com"] = "app.townsquare11.com is listed more than once." });
        }

        // Example 9 and C4: blocked in any position of the list and in any case.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task Validate_BlockedHost_IsD3_InAnyPosition(int position)
        {
            var domains = new List<string> { "a.example.com", "b.example.com", "c.example.com" };
            domains[position] = "Shop.SLSBLX.com";

            (await ErrorsOf(Validator("slsblx.com", "seliseblocks.com"), Request(List("r1", domains.ToArray()))))
                .Should().Equal(new Dictionary<string, string> { ["shop.slsblx.com"] = "shop.slsblx.com can't be used as a custom domain." });
        }

        [Fact]
        public async Task Validate_BlockedEntryInUpperCase_StillBlocks()
        {
            (await ErrorsOf(Validator("SeliseBlocks.COM"), Request(List("r1", "app.seliseblocks.com"))))
                .Should().ContainKey("app.seliseblocks.com").WhoseValue.Should().Be("app.seliseblocks.com can't be used as a custom domain.");
        }

        [Fact]
        public async Task Validate_SingleFieldBlocked_IsD3()
        {
            var request = Request(new RepoWithDomain { RepoId = "r1", CustomDeploymentDomain = "app.blocked.com" });

            (await ErrorsOf(Validator("blocked.com"), request))
                .Should().Equal(new Dictionary<string, string> { ["app.blocked.com"] = "app.blocked.com can't be used as a custom domain." });
        }

        [Fact]
        public async Task Validate_BlankBlockedEntry_IsIgnored()
        {
            // Every host "contains" an empty string; a blank entry must not block everything.
            (await Validator("", "   ").ValidateAsync(Request(List("r1", "app.example.com")))).IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task Validate_NoBlockedKey_BlocksNothing()
        {
            (await Validator().ValidateAsync(Request(List("r1", "shop.slsblx.com")))).IsValid.Should().BeTrue();
        }

        // C10 / A8: two failures on one host keep the first and never throw (today's ToDictionary crash).
        [Fact]
        public async Task Validate_TwoFailuresOnOneHost_KeepsTheFirst_AndDoesNotThrow()
        {
            // The second copy is repeated as well as blocked: the host keeps its first failure (D3), once.
            var request = Request(List("r1", "app.blocked.com", "app.blocked.com", "x.blocked.com"));

            var errors = await ErrorsOf(Validator("blocked.com"), request);

            errors.Should().Equal(new Dictionary<string, string>
            {
                ["app.blocked.com"] = "app.blocked.com can't be used as a custom domain.",
                ["x.blocked.com"] = "x.blocked.com can't be used as a custom domain.",
            });
        }

        [Fact]
        public async Task Validate_SeveralFailingHosts_ReturnsOneEntryEach()
        {
            var request = Request(List("r1", "bad host", "ok.example.com", "ok.example.com", "app.blocked.com"));

            (await ErrorsOf(Validator("blocked.com"), request)).Should().Equal(new Dictionary<string, string>
            {
                ["bad host"] = "bad host isn't a valid domain name.",
                ["ok.example.com"] = "ok.example.com is listed more than once.",
                ["app.blocked.com"] = "app.blocked.com can't be used as a custom domain.",
            });
        }

        [Fact]
        public async Task Validate_ListWinsOverTheSingleField()
        {
            // C13: the single field is ignored when a list is present, so its bad value is not checked.
            var request = Request(new RepoWithDomain
            {
                RepoId = "r1",
                CustomDeploymentDomain = "not valid",
                CustomDeploymentDomains = ["app.example.com"]
            });

            (await Validator().ValidateAsync(request)).IsValid.Should().BeTrue();
        }

        [Fact]
        public async Task Validate_EmptyListAndBlankSingleField_AreValid()
        {
            var request = Request(List("r1"), new RepoWithDomain { RepoId = "r2", CustomDeploymentDomain = "  " });

            (await Validator().ValidateAsync(request)).IsValid.Should().BeTrue();
        }

        // C21: a singleton must not capture the transient repository.
        [Fact]
        public void Constructor_HasNoRepositoryDependency()
        {
            var parameters = typeof(RepoDomainUpdateValidator).GetConstructors().SelectMany(c => c.GetParameters()).ToList();

            parameters.Select(p => p.ParameterType).Should().Equal(typeof(IConfiguration));
            typeof(RepoDomainUpdateValidator)
                .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Should().NotContain(f => f.FieldType == typeof(IRepoRepository));
        }
    }
}
