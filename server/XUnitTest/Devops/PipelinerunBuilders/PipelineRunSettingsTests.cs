using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Devops.DomainService.PipelinerunBuilders;
using Devops.DomainService.Shared.Services;
using FluentAssertions;

namespace XUnitTest.Devops.PipelinerunBuilders
{
    public class PipelineRunSettingsTests
    {
        private static string[] ParamNames => new[]
        {
            "repo-url", "image-reference", "revision", "app-name", "namespace",
            "username", "domains", "cpu", "memory", "sonar-project-key", "extra-args"
        };

        private static IDictionary<string, object> BuildRoot()
        {
            var paramList = new List<object>();
            foreach (var name in ParamNames)
            {
                paramList.Add(new Dictionary<object, object>
                {
                    ["name"] = name,
                    ["value"] = ""
                });
            }

            return new Dictionary<string, object>
            {
                ["apiVersion"] = "tekton.dev/v1beta1",
                ["kind"] = "PipelineRun",
                ["metadata"] = new Dictionary<object, object> { ["name"] = "" },
                ["spec"] = new Dictionary<object, object> { ["params"] = paramList }
            };
        }

        private static object GetParamValue(IDictionary<string, object> root, string key)
        {
            var spec = (IDictionary<object, object>)root["spec"];
            var list = (IList<object>)spec["params"];
            var item = list.OfType<IDictionary<object, object>>()
                .First(i => i["name"].ToString() == key);
            return item.TryGetValue("value", out var v) ? v : null;
        }

        [Fact]
        public void Build_AppliesRepoUrlWithAccessToken()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setAccessToken("tok123")
                .setRepoUrl("https://github.com/org/repo.git");

            var result = settings.build();

            GetParamValue(result, "repo-url").Should().Be("https://tok123@github.com/org/repo.git");
        }

        [Fact]
        public void Build_AppliesRepoUrlWithoutAccessToken()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setRepoUrl("https://github.com/org/repo.git");

            var result = settings.build();

            GetParamValue(result, "repo-url").Should().Be("https://github.com/org/repo.git");
        }

        [Fact]
        public void Build_HttpRepoUrlWithToken_PreservesScheme()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setAccessToken("abc")
                .setRepoUrl("http://example.com/repo.git");

            var result = settings.build();

            GetParamValue(result, "repo-url").Should().Be("http://abc@example.com/repo.git");
        }

        [Fact]
        public void SetAppName_FormatsAndLowercases()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setAppName("My App!Name");

            var result = settings.build();

            GetParamValue(result, "app-name").Should().Be("my-app-name");
        }

        [Fact]
        public void SetAppName_CutRightAfterAHyphen_DropsTheHyphenAndKeepsTheNamespace()
        {
            var result = new PipelineRunSettings(BuildRoot())
                .setAppName("sample-tool-main-exampleorganisation1-l3-react-examplecloudapp-campaign")
                .setParamNamespace("user1", "https://github.com/exampleorganisation1/l3-react-examplecloudapp-campaign")
                .build();

            GetParamValue(result, "app-name").Should().Be("sample-tool-main-exampleorganisation1-l3-react-examplecloudapp");
            GetParamValue(result, "namespace").Should().Be("sample-tool-main-exampleorganisation1-l3-react-examplecloudapp");
        }

        [Fact]
        public void SetAppName_AnyNameLength_GivesNamesKubernetesAccepts()
        {
            // Growing the project name moves every hyphen of the full name across the 63-character cut.
            for (var length = 1; length <= 70; length++)
            {
                var result = new PipelineRunSettings(BuildRoot())
                    .setAppName($"{new string('p', length)}-main-org-l3-react-app-web")
                    .setParamNamespace("user1", "https://github.com/org/l3-react-app-web")
                    .build();

                foreach (var param in new[] { "app-name", "namespace" })
                {
                    var name = GetParamValue(result, param).ToString();
                    name.Length.Should().BeLessThanOrEqualTo(63);
                    name.Should().MatchRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", "{0} must be valid for a project name of {1} characters", param, length);
                }
            }
        }

        [Fact]
        public void SetAppName_Null_GeneratesUnknownName()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setAppName(null);

            var result = settings.build();

            GetParamValue(result, "app-name").ToString().Should().StartWith("unknown-");
        }

        [Fact]
        public void SetMetadataNamespace_AppliedToMetadataName()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setMetadataNamespace("myrun");

            var result = settings.build();

            var metadata = (IDictionary<object, object>)result["metadata"];
            metadata["name"].Should().Be("myrun");
        }

        [Fact]
        public void SetDomain_StripsSchemeAndJoins()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setDomain("https://Default.com", "http://Custom.com");

            var result = settings.build();

            GetParamValue(result, "domains").Should().Be("default.com,custom.com");
        }

        [Fact]
        public void SetDomain_BlankCustom_OnlyDefault()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setDomain("https://only.com", "   ");

            var result = settings.build();

            GetParamValue(result, "domains").Should().Be("only.com");
        }

        [Fact]
        public void SetDomain_CustomDomainOnly_DeploysToTheCustomDomainAlone()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setDomain("https://Default.com", "http://Custom.com", customDomainOnly: true);

            var result = settings.build();

            GetParamValue(result, "domains").Should().Be("custom.com");
        }

        [Fact]
        public void SetDomain_CustomDomainOnly_WithoutACustomDomain_KeepsTheDefault()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setDomain("https://only.com", "   ", customDomainOnly: true);

            var result = settings.build();

            GetParamValue(result, "domains").Should().Be("only.com");
        }

        private static string Domains(string defaultDomain, IEnumerable<string> customDomains, bool customDomainOnly = false) =>
            GetParamValue(new PipelineRunSettings(BuildRoot()).setDomain(defaultDomain, customDomains, customDomainOnly).build(), "domains")?.ToString();

        // H6, example 2: the default host, then every custom host in list order.
        [Fact]
        public void SetDomain_SeveralCustomDomains_DefaultThenEachInOrder() =>
            Domains("https://r1.p.slsblx.com", new[] { "https://app.selise.club", "https://app.townsquare11.com" })
                .Should().Be("r1.p.slsblx.com,app.selise.club,app.townsquare11.com");

        // H7, example 3.
        [Fact]
        public void SetDomain_SeveralCustomDomains_CustomOnly_UsesThemAlone() =>
            Domains("https://r1.p.slsblx.com", new[] { "https://app.selise.club", "https://app.townsquare11.com" }, customDomainOnly: true)
                .Should().Be("app.selise.club,app.townsquare11.com");

        [Fact]
        public void SetDomain_NormalizesSchemeCaseTrailingSlashAndDot() =>
            Domains("HTTPS://R1.P.slsblx.com/", new[] { "http://APP.Selise.Club.", " https://app.townsquare11.com/ " })
                .Should().Be("r1.p.slsblx.com,app.selise.club,app.townsquare11.com");

        [Fact]
        public void SetDomain_RemovesRepeats_IncludingACustomHostEqualToTheDefault() =>
            Domains("https://r1.p.slsblx.com", new[] { "R1.p.slsblx.com", "https://a.example.com", "a.example.com/", "https://b.example.com" })
                .Should().Be("r1.p.slsblx.com,a.example.com,b.example.com");

        [Fact]
        public void SetDomain_CustomOnly_RemovesRepeats() =>
            Domains("https://r1.p.slsblx.com", new[] { "https://a.example.com", "A.example.com." }, customDomainOnly: true)
                .Should().Be("a.example.com");

        // Example 6 and C15: no custom domain left, the default host serves the app even with the flag on.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SetDomain_NoCustomDomains_KeepsTheDefault(bool customDomainOnly)
        {
            Domains("https://r1.p.slsblx.com", new string[0], customDomainOnly).Should().Be("r1.p.slsblx.com");
            Domains("https://r1.p.slsblx.com", null, customDomainOnly).Should().Be("r1.p.slsblx.com");
            Domains("https://r1.p.slsblx.com", new[] { " ", "" }, customDomainOnly).Should().Be("r1.p.slsblx.com");
        }

        // C2 at deploy: an old stored value that is not a host (comma, port, path) never becomes an Ingress host.
        [Fact]
        public void SetDomain_LeavesOutStoredValuesThatAreNotHosts() =>
            Domains("https://r1.p.slsblx.com", new[] { "a.example.com,b.example.com", "c.example.com:8080", "https://d.example.com", "e.example.com/x" }, customDomainOnly: false)
                .Should().Be("r1.p.slsblx.com,d.example.com");

        // H8 through the list overload: a one-entry list behaves exactly like the single-field call.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SetDomain_OneEntryList_MatchesTheSingleFieldOverload(bool customDomainOnly)
        {
            var single = GetParamValue(new PipelineRunSettings(BuildRoot()).setDomain("https://Default.com", "http://Custom.com", customDomainOnly).build(), "domains")?.ToString();
            Domains("https://Default.com", new[] { "http://Custom.com" }, customDomainOnly).Should().Be(single);
        }

        [Fact]
        public void SetParamNamespace_UsesRepoLastSegmentAndSetsSonarKey()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setAppName("myapp")
                .setParamNamespace("user1", "https://github.com/org/myrepo");

            var result = settings.build();

            GetParamValue(result, "namespace").Should().Be("myapp-myrepo");
            GetParamValue(result, "sonar-project-key").Should().Be("myapp-myrepo");
        }

        [Fact]
        public void SetSimpleValues_AreApplied()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setImageReference("img:1")
                .setBranchName("dev")
                .setUsername("alice")
                .setCpu("500m")
                .setMemory("256Mi");

            var result = settings.build();

            GetParamValue(result, "image-reference").Should().Be("img:1");
            GetParamValue(result, "revision").Should().Be("dev");
            GetParamValue(result, "username").Should().Be("alice");
            GetParamValue(result, "cpu").Should().Be("500m");
            GetParamValue(result, "memory").Should().Be("256Mi");
        }

        [Fact]
        public void SetCliBuildEnv_MapsKnownBranchToEnvironment()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("main");

            var result = settings.build();

            var value = GetParamValue(result, "extra-args") as IList<object>;
            value.Should().NotBeNull();
            value.Should().Contain("--build-arg");
            value.Should().Contain("ci_build=prod");
        }

        [Fact]
        public void SetCliBuildEnv_UnknownBranch_UsesRawValue()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("feature-x");

            var result = settings.build();

            var value = GetParamValue(result, "extra-args") as IList<object>;
            value.Should().Contain("ci_build=feature-x");
        }

        // ---- extra build args forwarded from the repository secret set ----

        [Fact]
        public void SetExtraBuildArgs_AppendsPairsAfterCiBuild()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("main")
                .setExtraBuildArgs(new Dictionary<string, string>
                {
                    ["VITE_BLOCKS_EXTRA_ARG"] = "NBM"
                });

            var value = settings.build();

            var args = (GetParamValue(value, "extra-args") as IList<object>)
                .Select(x => x?.ToString()).ToList();

            // ci_build stays first, so a Dockerfile that reads it is unaffected by the addition.
            args.Should().Equal(
                "--build-arg", "ci_build=prod",
                "--build-arg", "VITE_BLOCKS_EXTRA_ARG=NBM");
        }

        [Fact]
        public void SetExtraBuildArgs_EmptySet_LeavesTheRunUnchanged()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("main")
                .setExtraBuildArgs(new Dictionary<string, string>());

            var value = settings.build();

            var args = (GetParamValue(value, "extra-args") as IList<object>)
                .Select(x => x?.ToString()).ToList();

            args.Should().Equal("--build-arg", "ci_build=prod");
        }

        [Fact]
        public void SetExtraBuildArgs_Null_IsTreatedAsNoArgs()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("main")
                .setExtraBuildArgs(null);

            var value = settings.build();

            var args = (GetParamValue(value, "extra-args") as IList<object>)
                .Select(x => x?.ToString()).ToList();

            args.Should().Equal("--build-arg", "ci_build=prod");
        }

        /// <summary>
        /// A value carrying an equals sign, a space or a comma stays one argv entry. kaniko splits
        /// KEY=VALUE on the first equals, so the rest reaches the Dockerfile verbatim.
        /// </summary>
        [Fact]
        public void SetExtraBuildArgs_PreservesValuesVerbatim()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("main")
                .setExtraBuildArgs(new Dictionary<string, string>
                {
                    ["VITE_API_URL"] = "https://api.example.com/?a=1&b=2",
                    ["VITE_TITLE"] = "Hello World, again"
                });

            var value = settings.build();

            var args = (GetParamValue(value, "extra-args") as IList<object>)
                .Select(x => x?.ToString()).ToList();

            args.Should().Contain("VITE_API_URL=https://api.example.com/?a=1&b=2");
            args.Should().Contain("VITE_TITLE=Hello World, again");
        }

        [Fact]
        public void SetExtraBuildArgs_BlankKey_IsSkipped()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setCliBuildEnv("main")
                .setExtraBuildArgs(new Dictionary<string, string>
                {
                    ["   "] = "orphan",
                    ["VITE_KEPT"] = "yes"
                });

            var value = settings.build();

            var args = (GetParamValue(value, "extra-args") as IList<object>)
                .Select(x => x?.ToString()).ToList();

            args.Should().Equal(
                "--build-arg", "ci_build=prod",
                "--build-arg", "VITE_KEPT=yes");
        }

        /// <summary>
        /// Without a build env there is nothing to write, so the source document keeps whatever
        /// extra-args it shipped with - the behaviour a run had before repository args existed.
        /// </summary>
        [Fact]
        public void NoBuildEnvAndNoExtraArgs_LeavesTheDocumentValue()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root);

            var value = settings.build();

            GetParamValue(value, "extra-args").Should().Be("");
        }

        /// <summary>
        /// Repository args do not need a build env to travel.
        /// </summary>
        [Fact]
        public void SetExtraBuildArgs_WithoutBuildEnv_StillWritesThePairs()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setExtraBuildArgs(new Dictionary<string, string> { ["VITE_ONLY"] = "1" });

            var value = settings.build();

            var args = (GetParamValue(value, "extra-args") as IList<object>)
                .Select(x => x?.ToString()).ToList();

            args.Should().Equal("--build-arg", "VITE_ONLY=1");
        }

        [Fact]
        public void SetSonarQubeProjectKey_ReplacesSlashesWithDash()
        {
            var root = BuildRoot();
            var settings = new PipelineRunSettings(root)
                .setSonarQubeProjectKey("org/repo");

            var result = settings.build();

            GetParamValue(result, "sonar-project-key").Should().Be("org-repo");
        }

        [Fact]
        public void SetSonarQubeProjectKey_KeepsCase_TheNameTheScaLookupUses()
        {
            const string repoName = "SELISEdigitalplatforms/l3-react-selise-hrm";
            var result = new PipelineRunSettings(BuildRoot()).setSonarQubeProjectKey(repoName).build();

            GetParamValue(result, "sonar-project-key").Should().Be("SELISEdigitalplatforms-l3-react-selise-hrm")
                .And.Be(StringFormatterService.AnalysisProjectName(repoName));
        }

        [Fact]
        public void Build_MissingApiVersion_Throws()
        {
            var root = BuildRoot();
            root.Remove("apiVersion");
            var settings = new PipelineRunSettings(root);

            Action act = () => settings.build();

            act.Should().Throw<InvalidDataException>();
        }

        [Fact]
        public void Build_WrongKind_Throws()
        {
            var root = BuildRoot();
            root["kind"] = "Task";
            var settings = new PipelineRunSettings(root);

            Action act = () => settings.build();

            act.Should().Throw<InvalidDataException>();
        }

        [Fact]
        public void ApplyParams_MissingSpec_Throws()
        {
            var root = BuildRoot();
            root.Remove("spec");
            var settings = new PipelineRunSettings(root).setRepoUrl("https://github.com/x/y");

            Action act = () => settings.build();

            act.Should().Throw<InvalidDataException>();
        }
    }
}
