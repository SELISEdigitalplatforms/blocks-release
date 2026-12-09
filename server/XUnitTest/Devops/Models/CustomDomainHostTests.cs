using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Request;
using FluentAssertions;

namespace XUnitTest.Devops.Models
{
    /// <summary>
    /// The host every custom-domain comparison uses (spec §3 "Normalization") and the format check (§6.3 check 2, C2).
    /// </summary>
    public class CustomDomainHostTests
    {
        // ---- Normalize ----

        [Theory]
        [InlineData("app.example.com", "app.example.com")]
        [InlineData("https://app.example.com", "app.example.com")]
        [InlineData("http://app.example.com", "app.example.com")]
        [InlineData("HTTPS://App.X.com/", "app.x.com")]
        [InlineData("https://app.x.com.", "app.x.com")]
        [InlineData("https://app.x.com./", "app.x.com")]
        [InlineData("  APP.Example.COM  ", "app.example.com")]
        [InlineData("app.example.com//", "app.example.com/")]
        [InlineData("app.example.com..", "app.example.com.")]
        [InlineData("ftp://app.example.com", "ftp://app.example.com")]
        [InlineData("https://https://app.example.com", "https://app.example.com")]
        [InlineData("", "")]
        [InlineData("   ", "")]
        [InlineData(null, "")]
        public void Normalize_TrimsLowercasesAndRemovesSchemeAndOneTrailingSlashThenDot(string value, string expected) =>
            CustomDomainHost.Normalize(value).Should().Be(expected);

        // C2: case folding must not turn a non-ASCII character into an ASCII host (the Kelvin sign folds to "k").
        [Fact]
        public void Normalize_NonAscii_IsNotFoldedIntoAValidHost() =>
            CustomDomainHost.IsValid(CustomDomainHost.Normalize("\u212Aelvin.example.com")).Should().BeFalse();

        // ---- IsValid (C2) ----

        [Theory]
        [InlineData("app.example.com")]
        [InlineData("a.b")]
        [InlineData("my-app.example-site.co.uk")]
        [InlineData("123.example.com")]
        [InlineData("xn--bcher-kva.example")]
        [InlineData("app.xn--p1ai")]
        public void IsValid_AcceptsHostNames(string host) => CustomDomainHost.IsValid(host).Should().BeTrue();

        [Theory]
        [InlineData("a.example.com,b.example.com")] // comma: would become a second Ingress host
        [InlineData("app example.com")]             // space
        [InlineData("app.example.com:8080")]        // port
        [InlineData("app.example.com/path")]        // path
        [InlineData("app.example.com?x=1")]         // query
        [InlineData("*.example.com")]               // wildcard
        [InlineData("my_app.example.com")]          // underscore
        [InlineData("bücher.example")]              // non-ASCII (must be sent as xn--)
        [InlineData("localhost")]                   // one label
        [InlineData("-app.example.com")]            // leading hyphen
        [InlineData("app-.example.com")]            // trailing hyphen
        [InlineData("app..example.com")]            // empty label
        [InlineData(".example.com")]                // empty first label
        [InlineData("APP.example.com")]             // not normalized
        [InlineData("https://app.example.com")]     // not normalized
        [InlineData("")]
        [InlineData(null)]
        public void IsValid_RefusesEveryC2Case(string host) => CustomDomainHost.IsValid(host).Should().BeFalse();

        [Fact]
        public void IsValid_LabelOf63Characters_IsAccepted_64IsRefused()
        {
            CustomDomainHost.IsValid(new string('a', 63) + ".com").Should().BeTrue();
            CustomDomainHost.IsValid(new string('a', 64) + ".com").Should().BeFalse();
        }

        [Fact]
        public void IsValid_HostOf253Characters_IsAccepted_254IsRefused()
        {
            // 63 + 1 + 63 + 1 + 63 + 1 + 61 = 253
            var host253 = string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61));
            host253.Length.Should().Be(253);
            CustomDomainHost.IsValid(host253).Should().BeTrue();

            var host254 = host253 + "d";
            host254.Length.Should().Be(254);
            CustomDomainHost.IsValid(host254).Should().BeFalse();
        }

        // ---- Stored form and the stored list ----

        [Fact]
        public void ToStored_PrefixesHttps() => CustomDomainHost.ToStored("app.example.com").Should().Be("https://app.example.com");

        [Fact]
        public void StoredUrls_PrefersTheList_SkippingBlankEntries()
        {
            CustomDomainHost.StoredUrls(["https://a.example.com", " ", "https://b.example.com"], "https://single.example.com")
                .Should().Equal("https://a.example.com", "https://b.example.com");
        }

        // C14: a document written before the list existed counts as a one-entry list.
        [Fact]
        public void StoredUrls_WithoutAList_UsesTheSingleField()
        {
            CustomDomainHost.StoredUrls(null, "https://single.example.com").Should().Equal("https://single.example.com");
            CustomDomainHost.StoredUrls([], "https://single.example.com").Should().Equal("https://single.example.com");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public void StoredUrls_WithNothingStored_IsEmpty(string single) =>
            CustomDomainHost.StoredUrls(null, single).Should().BeEmpty();

        [Fact]
        public void StoredUrls_OfARepo()
        {
            CustomDomainHost.StoredUrls((Repo)null).Should().BeEmpty();
            CustomDomainHost.StoredUrls(new Repo { CustomDeploymentUrl = "https://legacy.example.com" })
                .Should().Equal("https://legacy.example.com");
            CustomDomainHost.StoredUrls(new Repo
            {
                CustomDeploymentUrl = "https://a.example.com",
                CustomDeploymentUrls = ["https://a.example.com", "https://b.example.com"]
            }).Should().Equal("https://a.example.com", "https://b.example.com");
        }

        [Fact]
        public void Hosts_NormalizesDropsBlanksAndRepeats_KeepingOrder()
        {
            CustomDomainHost.Hosts(["https://B.example.com/", null, "a.example.com", " ", "b.example.com.", "A.EXAMPLE.COM"])
                .Should().Equal("b.example.com", "a.example.com");
        }

        // ---- Requested (C12, C13) ----

        [Fact]
        public void Requested_ListPresent_WinsOverTheSingleField()
        {
            CustomDomainHost.Requested(new RepoWithDomain { CustomDeploymentDomain = "single.example.com", CustomDeploymentDomains = ["a.example.com"] })
                .Should().Equal("a.example.com");
        }

        [Fact]
        public void Requested_EmptyList_IsAnEmptyListNotNull()
        {
            CustomDomainHost.Requested(new RepoWithDomain { CustomDeploymentDomain = "single.example.com", CustomDeploymentDomains = [] })
                .Should().NotBeNull().And.BeEmpty();
        }

        [Fact]
        public void Requested_SingleFieldOnly_IsAOneEntryList()
        {
            CustomDomainHost.Requested(new RepoWithDomain { CustomDeploymentDomain = "single.example.com" })
                .Should().Equal("single.example.com");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Requested_BlankSingleFieldWithoutAList_IsNull(string single) =>
            CustomDomainHost.Requested(new RepoWithDomain { CustomDeploymentDomain = single }).Should().BeNull();

        // ---- StoredFormPattern (C6, C22) ----

        [Theory]
        [InlineData("app.x.com")]
        [InlineData("https://app.x.com")]
        [InlineData("http://app.x.com")]
        [InlineData("HTTPS://App.X.com/")]
        [InlineData("https://app.x.com.")]
        [InlineData("https://app.x.com./")]
        [InlineData("  https://app.x.com  ")]
        public void StoredFormPattern_MatchesEveryStoredForm(string stored) =>
            Regex.IsMatch(stored, CustomDomainHost.StoredFormPattern("app.x.com"), RegexOptions.IgnoreCase).Should().BeTrue();

        [Theory]
        [InlineData("other.app.x.com")]
        [InlineData("app.x.com.evil.com")]
        [InlineData("appxx.com")]
        [InlineData("https://app.x.co")]
        [InlineData("ftp://app.x.com")]
        public void StoredFormPattern_DoesNotMatchOtherHosts(string stored) =>
            Regex.IsMatch(stored, CustomDomainHost.StoredFormPattern("app.x.com"), RegexOptions.IgnoreCase).Should().BeFalse();
    }
}
