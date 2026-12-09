using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Blocks.Genesis;
using Blocks.Genesis.DataAccess.Rules;
using Blocks.Genesis.Entities.Release;
using Devops.DomainService.Deployment.Entities;
using Devops.DomainService.Deployment.Models;
using Devops.DomainService.Deployment.Models.Request;
using Devops.DomainService.Shared.Entities;
using Devops.DomainService.Shared.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Moq;
using Xunit;

namespace XUnitTest.Devops.Deployment
{
    /// <summary>
    /// The repo-update service (spec §6.3-§6.6) over mocked repositories and the real request validator: the checks
    /// that read data (R5-R7, D4-D6), the write order and its compensation, and the domain-usage lookup.
    /// The project matches spec §7: tenant P, verified app.selise.club, app.townsquare11.com and web.example.com,
    /// blocked slsblx.com and seliseblocks.com.
    /// </summary>
    public class RepoCustomDomainServiceTests : IDisposable
    {
        private const string P = "P";
        private static readonly string[] Verified = ["https://app.selise.club", "https://app.townsquare11.com", "https://web.example.com"];

        private readonly DeploymentServiceFactory _f = new();
        private readonly List<string> _order = new();
        private readonly List<RepoCustomDomain> _inserted = new();
        private readonly List<List<string>> _deleted = new();
        private readonly List<(string RepoId, List<string> Urls)> _updated = new();
        private readonly List<string> _notified = new();

        public RepoCustomDomainServiceTests()
        {
            SetContext(P);
            _f.Notification.Setup(n => n.SendBuiltInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IDictionary<string, object>>()))
                .Callback<string, string, IEnumerable<string>, IDictionary<string, object>>((_, config, _, _) => _notified.Add(config))
                .ReturnsAsync(true);
        }

        public void Dispose() => BlocksContext.ClearContext();

        private static void SetContext(string tenantId) =>
            BlocksContext.SetContext(BlocksContext.Create(
                tenantId, new[] { "role" }, "user-1", true, "uri", "org",
                DateTime.UtcNow.AddHours(1), "e@x.com", new[] { "perm" }, "octo",
                "phone", "display", "oauth", tenantId));

        /// <summary>R1 of spec §7: a repository written before the list existed, holding app.selise.club.</summary>
        private static Repo R1(params string[] list) => new()
        {
            ItemId = "R1",
            ProjectId = P,
            RepoName = "org/app",
            CustomDeploymentUrl = list.Length > 0 ? list[0] : "https://app.selise.club",
            CustomDeploymentUrls = list.Length > 0 ? list.ToList() : null
        };

        private static RepoCustomDomain Row(string repoId, string stored, string projectId = P, string itemId = null) => new()
        {
            ItemId = itemId ?? Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            RepoId = repoId,
            CustomDeploymentDomain = stored
        };

        /// <summary>Arranges a save that passes, then records every write in <see cref="_order"/>.</summary>
        private void Arrange(Repo repo, List<RepoCustomDomain> rows = null, params Repo[] more)
        {
            _f.ArrangeCustomDomainSave(P, repo, Verified, rows);
            foreach (var other in more)
            {
                _f.RepoRepo.Setup(r => r.GetRepo(other.ItemId, P)).ReturnsAsync(other);
                _f.RepoRepo.Setup(r => r.CanEditRepoAsync(other.ItemId)).ReturnsAsync(true);
            }
            _f.RepoRepo.Setup(r => r.InsertRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<RepoCustomDomain>>()))
                .Callback<IReadOnlyCollection<RepoCustomDomain>>(added => { _order.Add("insert"); _inserted.AddRange(added); })
                .Returns(Task.CompletedTask);
            _f.RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Callback<string, IReadOnlyList<string>>((id, urls) => { _order.Add("update"); _updated.Add((id, urls.ToList())); })
                .ReturnsAsync(new BulkOperationSummary { RequestedCount = 1, MatchedCount = 1, ModifiedCount = 1, IsAcknowledged = true });
            _f.RepoRepo.Setup(r => r.DeleteRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()))
                .Callback<IReadOnlyCollection<string>>(ids => { _order.Add("delete"); _deleted.Add(ids.ToList()); })
                .Returns(Task.CompletedTask);
        }

        private Task<BaseApiResponse> Save(params RepoWithDomain[] entries) =>
            _f.CustomDomainService().UpdateAsync(new RepoDomainUpdateRequest { ProjectEnv = "prod", repoWithDomains = entries.ToList() });

        private static RepoWithDomain List(string repoId, params string[] domains) =>
            new() { RepoId = repoId, RepoUrl = "https://github.com/org/app", CustomDeploymentDomains = domains.ToList() };

        private static RepoWithDomain Single(string repoId, string domain) =>
            new() { RepoId = repoId, RepoUrl = "https://github.com/org/app", CustomDeploymentDomain = domain };

        private void ShouldBeRefused(BaseApiResponse result, Dictionary<string, string> errors)
        {
            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().Be("Custom domains not saved.");
            result.Errors.Should().Equal(errors);
            NothingWritten();
            _notified.Should().BeEmpty("refusals are answered, not notified");
        }

        private void NothingWritten()
        {
            _f.RepoRepo.Verify(r => r.InsertRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<RepoCustomDomain>>()), Times.Never);
            _f.RepoRepo.Verify(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
            _f.RepoRepo.Verify(r => r.DeleteRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
        }

        private static void ShouldBeSaved(BaseApiResponse result, int modified = 1)
        {
            result.IsSuccess.Should().BeTrue(result.Message);
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Message.Should().Be($"Modified: {modified} repository custom domains");
        }

        // ---- R1 ----

        [Fact]
        public async Task NoTenantContext_IsR1_WithoutErrors()
        {
            BlocksContext.ClearContext();

            var result = await Save(List("R1", "app.selise.club"));

            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().Be("Tenant context not found.");
            result.Errors.Should().BeNullOrEmpty();
            _f.RepoRepo.VerifyNoOtherCalls();
        }

        // ---- Validator refusals reach the caller with the same envelope (C1, C10: no statusCode 0) ----

        [Fact]
        public async Task ValidatorRefusal_ComesBackAs400_WithEveryHost_AndNoDatabaseCall()
        {
            Arrange(R1());

            var result = await Save(List("R1", "a.example.com,b.example.com", "shop.slsblx.com", "web.example.com", "WEB.example.com"));

            ShouldBeRefused(result, new Dictionary<string, string>
            {
                ["a.example.com,b.example.com"] = "a.example.com,b.example.com isn't a valid domain name.",
                ["shop.slsblx.com"] = "shop.slsblx.com can't be used as a custom domain.",
                ["web.example.com"] = "web.example.com is listed more than once.",
            });
            _f.RepoRepo.Verify(r => r.GetRepo(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        // R2: a missing body is refused like an empty list, without a failure notification.
        [Fact]
        public async Task NullRequest_IsR2_WithoutANotification()
        {
            Arrange(R1());

            var result = await _f.CustomDomainService().UpdateAsync(null!);

            ShouldBeRefused(result, new Dictionary<string, string> { ["repoWithDomains"] = "Repo domain list is required." });
            _f.Notification.VerifyNoOtherCalls();
        }

        // ---- R5 (C7) ----

        // Example 12: an unknown repository reserves nothing.
        [Fact]
        public async Task UnknownRepo_IsR5_AndReservesNothing()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.GetRepo("nope", P)).ReturnsAsync((Repo)null);

            var result = await Save(List("nope", "web.example.com"));

            ShouldBeRefused(result, new Dictionary<string, string> { ["repoWithDomains"] = "Repository nope was not found in this project." });
            _f.TenantLookup.Verify(t => t.GetProjectAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task ArchivedRepo_ReadsAsNull_IsR5()
        {
            // GetRepo(repoId, tenant) excludes archived repositories, so an archived one reads as null.
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.GetRepo("R1", P)).ReturnsAsync((Repo)null);

            ShouldBeRefused(await Save(List("R1", "web.example.com")),
                new Dictionary<string, string> { ["repoWithDomains"] = "Repository R1 was not found in this project." });
        }

        [Fact]
        public async Task RepoOfAnotherProject_IsR5()
        {
            var foreign = R1();
            foreign.ProjectId = "Q";
            Arrange(foreign);

            ShouldBeRefused(await Save(List("R1", "web.example.com")),
                new Dictionary<string, string> { ["repoWithDomains"] = "Repository R1 was not found in this project." });
        }

        [Fact]
        public async Task R5_StopsAtTheFirstUnknownRepo_TrimmingItsId()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.GetRepo("nope", P)).ReturnsAsync((Repo)null);

            var result = await Save(List(" nope ", "web.example.com"), List("R1", "app.selise.club"));

            result.Errors.Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Repository nope was not found in this project." });
            _f.RepoRepo.Verify(r => r.GetRepo("R1", It.IsAny<string>()), Times.Never);
        }

        // ---- R6 (C8) ----

        [Fact]
        public async Task EditPolicyDenies_IsR6_BeforeAnyWrite()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.CanEditRepoAsync("R1")).ReturnsAsync(false);

            ShouldBeRefused(await Save(List("R1", "web.example.com")),
                new Dictionary<string, string> { ["repoWithDomains"] = "You can't change the custom domains of repository R1." });
            _f.TenantLookup.Verify(t => t.GetProjectAsync(It.IsAny<string>()), Times.Never);
        }

        // ---- R7 (C9), example 14 ----

        public static TheoryData<Exception> TenantReadFailures() => new()
        {
            new InvalidOperationException("Failed to read project P."),
            new MongoException("tenants down"),
        };

        [Theory]
        [MemberData(nameof(TenantReadFailures))]
        public async Task TenantReadThrows_WhileAddingADomain_IsR7(Exception failure)
        {
            Arrange(R1());
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ThrowsAsync(failure);

            ShouldBeRefused(await Save(List("R1", "app.selise.club", "web.example.com")),
                new Dictionary<string, string> { ["repoWithDomains"] = "Couldn't check this project's domains. Try again." });
            _f.CustomDomainLogger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Exception == failure);
        }

        [Fact]
        public async Task TenantReadFindsNoProject_IsR7()
        {
            Arrange(R1());
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ReturnsAsync((Tenant)null);

            ShouldBeRefused(await Save(List("R1", "web.example.com")),
                new Dictionary<string, string> { ["repoWithDomains"] = "Couldn't check this project's domains. Try again." });
        }

        [Fact]
        public async Task TenantReadThrowsSomethingElse_IsSomethingWentWrong()
        {
            Arrange(R1());
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ThrowsAsync(new TimeoutException("secret-host timed out"));

            var result = await Save(List("R1", "web.example.com"));

            result.Message.Should().Be("Something went wrong.");
            result.Message.Should().NotContain("secret-host");
            NothingWritten();
        }

        // The tenant is read only when at least one domain is new; a broken read then can't refuse a save.
        [Fact]
        public async Task NoNewDomain_DoesNotReadTheTenant()
        {
            Arrange(R1("https://app.selise.club", "https://app.townsquare11.com"));
            _f.TenantLookup.Setup(t => t.GetProjectAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("would be R7"));

            // Example 5 / reorder: nothing new.
            var result = await Save(Single("R1", "app.townsquare11.com"));

            ShouldBeSaved(result);
            _f.TenantLookup.Verify(t => t.GetProjectAsync(It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task NewDomain_ReadsTheTenantOncePerRequest()
        {
            var r2 = new Repo { ItemId = "R2", ProjectId = P, RepoName = "org/web" };
            Arrange(R1(), more: r2);

            ShouldBeSaved(await Save(List("R1", "app.selise.club", "web.example.com"), List("R2", "app.townsquare11.com")), modified: 2);

            _f.TenantLookup.Verify(t => t.GetProjectAsync(P), Times.Once);
            _f.RepoRepo.Verify(r => r.FindRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
        }

        // ---- D4 (C5), examples 10 and 13 ----

        [Fact]
        public async Task NotAVerifiedDomain_IsD4()
        {
            Arrange(R1());

            ShouldBeRefused(await Save(List("R1", "new.example.org")), new Dictionary<string, string>
            {
                ["new.example.org"] = "new.example.org isn't a verified domain of this project. Add and verify it in Domains first."
            });
        }

        [Fact]
        public async Task AnUnverifiedApplication_DoesNotCount_AndVerifiedOnesMatchInAnyStoredForm()
        {
            Arrange(R1());
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ReturnsAsync(new Tenant { DbConnectionString = null!, JwtTokenParameters = null!,
                TenantId = P,
                Applications =
                [
                    new() { Domain = "https://pending.example.com", IsDomainVerified = false },
                    new() { Domain = "HTTPS://Web.Example.com/", IsDomainVerified = true },
                    null,
                ]
            });

            var result = await Save(List("R1", "web.example.com", "pending.example.com"));

            result.Errors.Should().Equal(new Dictionary<string, string>
            {
                ["pending.example.com"] = "pending.example.com isn't a verified domain of this project. Add and verify it in Domains first."
            });
        }

        [Fact]
        public async Task ATenantWithoutApplications_RefusesEveryNewDomain()
        {
            Arrange(R1());
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ReturnsAsync(new Tenant { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = P, Applications = null });

            (await Save(List("R1", "web.example.com"))).Errors.Should().ContainKey("web.example.com");
        }

        // Example 13 and C5: a domain the repository already holds is exempt, even when it left Applications.
        [Fact]
        public async Task ExistingDomain_IsExemptFromTheVerifiedCheck()
        {
            Arrange(R1(), [Row("R1", "https://app.selise.club")]);
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ReturnsAsync(new Tenant { DbConnectionString = null!, JwtTokenParameters = null!,
                TenantId = P,
                Applications = [new() { Domain = "https://web.example.com", IsDomainVerified = true }]
            });

            ShouldBeSaved(await Save(List("R1", "https://app.selise.club", "web.example.com")));

            _updated.Single().Urls.Should().Equal("https://app.selise.club", "https://web.example.com");
            _inserted.Select(r => r.CustomDeploymentDomain).Should().Equal("https://web.example.com");
        }

        // ---- D5 (C6, C22), example 11 ----

        [Theory]
        [InlineData("app.townsquare11.com")]
        [InlineData("HTTPS://App.Townsquare11.com/")]
        [InlineData("https://app.townsquare11.com.")]
        public async Task UsedByAnotherRepository_InAnyProject_InAnyStoredForm_IsD5(string stored)
        {
            Arrange(R1(), [Row("R2", stored, projectId: "Q")]);

            ShouldBeRefused(await Save(List("R1", "https://app.townsquare11.com")), new Dictionary<string, string>
            {
                ["app.townsquare11.com"] = "app.townsquare11.com is already used by another repository. Remove it there first."
            });
            _f.RepoRepo.Verify(r => r.FindRepoCustomDomainsAsync(P,
                It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "R1" })),
                It.Is<IReadOnlyCollection<string>>(hosts => hosts.SequenceEqual(new[] { "app.townsquare11.com" }))), Times.Once);
        }

        // C22: the repository's own old rows, in any stored form, are neither a conflict nor duplicated.
        [Theory]
        [InlineData("app.townsquare11.com")]
        [InlineData("HTTPS://App.Townsquare11.com/")]
        [InlineData("https://app.townsquare11.com.")]
        public async Task OwnRowInAnyStoredForm_IsNotAConflict_AndIsNotDuplicated(string stored)
        {
            Arrange(R1(), [Row("R1", "https://app.selise.club", itemId: "own-1"), Row("R1", stored, itemId: "own-2")]);

            ShouldBeSaved(await Save(List("R1", "https://app.selise.club", "https://app.townsquare11.com")));

            _inserted.Should().BeEmpty();
            _deleted.Should().ContainSingle().Which.Should().BeEmpty();
        }

        [Fact]
        public async Task SeveralOwnRowsOfOneHost_AreAllKeptWhileTheHostStays_AndAllDeletedWhenItGoes()
        {
            var rows = new List<RepoCustomDomain>
            {
                Row("R1", "https://app.selise.club", itemId: "a"),
                Row("R1", "APP.selise.club", itemId: "b"),
                Row("R1", "https://web.example.com", itemId: "c"),
            };
            Arrange(R1("https://app.selise.club", "https://web.example.com"), rows);

            ShouldBeSaved(await Save(List("R1", "web.example.com")));

            _inserted.Should().BeEmpty();
            _deleted.Single().Should().BeEquivalentTo(["a", "b"]);
        }

        [Fact]
        public async Task OwnRowOfAnotherProject_DoesNotCountAsOwn()
        {
            // Same repository id in another project: that row belongs to someone else.
            Arrange(R1(), [Row("R1", "https://app.selise.club"), Row("R1", "https://web.example.com", projectId: "Q", itemId: "foreign")]);

            ShouldBeSaved(await Save(List("R1", "app.selise.club", "web.example.com")));

            _inserted.Select(r => r.CustomDeploymentDomain).Should().Equal("https://web.example.com");
            _deleted.Single().Should().NotContain("foreign");
        }

        // ---- D6 ----

        [Fact]
        public async Task DataRuleRefusal_IsD6_WithTheRulesOwnMessage()
        {
            Arrange(R1());
            var validation = new DataValidationResult();
            validation.AddError("CustomDeploymentUrl", "CustomDeploymentUrl must end with .example.com", "Pattern");
            _f.RepoRepo.Setup(r => r.CheckRepoCustomDomainAsync("https://app.selise.club"))
                .ThrowsAsync(new DataValidationException(validation));

            ShouldBeRefused(await Save(List("R1", "app.selise.club", "web.example.com")), new Dictionary<string, string>
            {
                ["app.selise.club"] = "CustomDeploymentUrl must end with .example.com"
            });
            _f.RepoRepo.Verify(r => r.CheckRepoCustomDomainAsync("https://web.example.com"), Times.Once);
        }

        [Fact]
        public async Task DataRules_RunForEveryFinalDomain_InStoredForm()
        {
            Arrange(R1());

            ShouldBeSaved(await Save(List("R1", "APP.selise.club/", "web.example.com")));

            _f.RepoRepo.Verify(r => r.CheckRepoCustomDomainAsync("https://app.selise.club"), Times.Once);
            _f.RepoRepo.Verify(r => r.CheckRepoCustomDomainAsync("https://web.example.com"), Times.Once);
        }

        [Fact]
        public async Task DataRules_DoNotRun_WhenAnEarlierCheckFailed()
        {
            Arrange(R1());

            await Save(List("R1", "new.example.org"));

            _f.RepoRepo.Verify(r => r.CheckRepoCustomDomainAsync(It.IsAny<string>()), Times.Never);
        }

        // ---- C10: several failing hosts together ----

        [Fact]
        public async Task SeveralFailures_ReturnOneEntryPerHost_KeepingEachHostsFirstFailure()
        {
            // new.example.org: not verified (D4) and also used elsewhere: keeps D4. web.example.com: verified but used (D5).
            Arrange(R1(), [Row("R2", "https://new.example.org", projectId: "Q"), Row("R3", "web.example.com", projectId: "Q")]);

            ShouldBeRefused(await Save(List("R1", "new.example.org", "web.example.com", "app.townsquare11.com")), new Dictionary<string, string>
            {
                ["new.example.org"] = "new.example.org isn't a verified domain of this project. Add and verify it in Domains first.",
                ["web.example.com"] = "web.example.com is already used by another repository. Remove it there first.",
            });
        }

        // ---- Saves: examples 1, 4, 5, 6 (H1-H5, H13) ----

        // Example 1, H1, H2.
        [Fact]
        public async Task Example1_AddsASecondDomain()
        {
            Arrange(R1(), [Row("R1", "https://app.selise.club", itemId: "own")]);

            ShouldBeSaved(await Save(List("R1", "https://app.selise.club", "APP.townsquare11.com.")));

            _updated.Should().ContainSingle().Which.RepoId.Should().Be("R1");
            _updated.Single().Urls.Should().Equal("https://app.selise.club", "https://app.townsquare11.com");
            _inserted.Should().ContainSingle().Which.Should().BeEquivalentTo(new
            {
                ProjectId = P,
                ProjectEnv = "prod",
                RepoId = "R1",
                RepoUrl = "https://github.com/org/app",
                CustomDeploymentDomain = "https://app.townsquare11.com"
            });
            _inserted.Single().ItemId.Should().NotBeNullOrWhiteSpace();
            _deleted.Single().Should().BeEmpty();
        }

        // A kept domain without a reservation row (written before reservations existed) gets its row on the next save.
        [Fact]
        public async Task KeptDomainWithoutARow_IsReserved()
        {
            Arrange(R1());

            ShouldBeSaved(await Save(List("R1", "app.selise.club")));

            _inserted.Select(r => r.CustomDeploymentDomain).Should().Equal("https://app.selise.club");
        }

        // Example 4, H5: the single field replaces only the primary.
        [Fact]
        public async Task Example4_SingleField_ReplacesThePrimary()
        {
            Arrange(R1("https://app.selise.club", "https://app.townsquare11.com"),
                [Row("R1", "https://app.selise.club", itemId: "selise"), Row("R1", "https://app.townsquare11.com", itemId: "town")]);

            ShouldBeSaved(await Save(Single("R1", "web.example.com")));

            _updated.Single().Urls.Should().Equal("https://web.example.com", "https://app.townsquare11.com");
            _inserted.Select(r => r.CustomDeploymentDomain).Should().Equal("https://web.example.com");
            _deleted.Single().Should().Equal("selise");
        }

        // Example 5, H5: a domain already in the list moves to first; nothing reserved or freed.
        [Fact]
        public async Task Example5_SingleField_MovesAnExistingDomainFirst()
        {
            Arrange(R1("https://web.example.com", "https://app.townsquare11.com"),
                [Row("R1", "https://web.example.com", itemId: "web"), Row("R1", "https://app.townsquare11.com", itemId: "town")]);

            ShouldBeSaved(await Save(Single("R1", "APP.townsquare11.com")));

            _updated.Single().Urls.Should().Equal("https://app.townsquare11.com", "https://web.example.com");
            _inserted.Should().BeEmpty();
            _deleted.Single().Should().BeEmpty();
        }

        [Fact]
        public async Task SingleField_OnARepoWithoutDomains_BecomesTheOnlyEntry()
        {
            var repo = new Repo { ItemId = "R1", ProjectId = P };
            Arrange(repo);

            ShouldBeSaved(await Save(Single("R1", "web.example.com")));

            _updated.Single().Urls.Should().Equal("https://web.example.com");
        }

        // C14: a legacy document's single field is a one-entry list for saves.
        [Fact]
        public async Task LegacyDocument_SingleFieldIsTheStoredList()
        {
            Arrange(R1(), [Row("R1", "https://app.selise.club", itemId: "selise")]);

            ShouldBeSaved(await Save(Single("R1", "web.example.com")));

            _updated.Single().Urls.Should().Equal("https://web.example.com");
            _deleted.Single().Should().Equal("selise");
        }

        // Example 6, H4: an empty list removes every domain and frees every row.
        [Fact]
        public async Task Example6_EmptyList_RemovesEverything()
        {
            Arrange(R1("https://web.example.com", "https://app.townsquare11.com"),
                [Row("R1", "https://web.example.com", itemId: "web"), Row("R1", "app.townsquare11.com", itemId: "town")]);

            ShouldBeSaved(await Save(List("R1")));

            _updated.Single().Urls.Should().BeEmpty();
            _inserted.Should().BeEmpty();
            _deleted.Single().Should().BeEquivalentTo(["web", "town"]);
            _f.TenantLookup.Verify(t => t.GetProjectAsync(It.IsAny<string>()), Times.Never);
        }

        // C12: a blank single field without a list leaves that repository alone.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task BlankSingleField_LeavesTheRepositoryUnchanged(string blank)
        {
            Arrange(R1());

            ShouldBeSaved(await Save(Single("R1", blank)), modified: 0);

            NothingWritten();
            _f.RepoRepo.Verify(r => r.FindRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()), Times.Never);
        }

        [Fact]
        public async Task BlankSingleField_StillChecksTheRepository()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.GetRepo("R1", P)).ReturnsAsync((Repo)null);

            (await Save(Single("R1", " "))).Errors.Should().ContainKey("repoWithDomains");
        }

        [Fact]
        public async Task BlankEntryNextToAChangedOne_CountsOnlyTheChangedRepository()
        {
            var r2 = new Repo { ItemId = "R2", ProjectId = P };
            Arrange(R1(), more: r2);

            ShouldBeSaved(await Save(Single("R2", ""), List("R1", "app.selise.club", "web.example.com")));

            _updated.Select(u => u.RepoId).Should().Equal("R1");
        }

        // C13: both sent, the list wins.
        [Fact]
        public async Task ListAndSingleField_TheListWins()
        {
            Arrange(R1());

            ShouldBeSaved(await Save(new RepoWithDomain
            {
                RepoId = "R1",
                CustomDeploymentDomain = "web.example.com",
                CustomDeploymentDomains = ["app.townsquare11.com"]
            }));

            _updated.Single().Urls.Should().Equal("https://app.townsquare11.com");
        }

        [Fact]
        public async Task ModifiedCount_IsTheNumberOfChangedDocuments()
        {
            var r2 = new Repo { ItemId = "R2", ProjectId = P };
            Arrange(R1(), more: r2);
            _f.RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync("R2", It.IsAny<IReadOnlyList<string>>()))
                .ReturnsAsync(new BulkOperationSummary { RequestedCount = 1, MatchedCount = 1, ModifiedCount = 0, IsAcknowledged = true });

            ShouldBeSaved(await Save(List("R1", "app.selise.club"), List("R2")), modified: 1);
        }

        // ---- Write order and compensation (C11) ----

        [Fact]
        public async Task Writes_ReserveThenUpdateThenFree_PerRepository()
        {
            var r2 = new Repo { ItemId = "R2", ProjectId = P, CustomDeploymentUrl = "https://app.townsquare11.com" };
            Arrange(R1(), [Row("R1", "https://app.selise.club", itemId: "selise"), Row("R2", "https://app.townsquare11.com", itemId: "town")], r2);

            ShouldBeSaved(await Save(List("R1", "web.example.com"), List("R2")), modified: 2);

            _order.Should().Equal("insert", "update", "delete", "insert", "update", "delete");
            _updated.Select(u => u.RepoId).Should().Equal("R1", "R2");
            _deleted.Should().BeEquivalentTo(new[] { new[] { "selise" }, new[] { "town" } }, o => o.WithStrictOrdering());
        }

        [Fact]
        public async Task Writes_InStrictSequence_WithMockSequence()
        {
            var repos = new Mock<global::Devops.DomainService.Deployment.Interfaces.IRepoRepository>(MockBehavior.Strict);
            var sequence = new MockSequence();
            repos.Setup(r => r.GetRepo("R1", P)).ReturnsAsync(R1());
            repos.Setup(r => r.CanEditRepoAsync("R1")).ReturnsAsync(true);
            repos.Setup(r => r.FindRepoCustomDomainsAsync(P, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>()))
                .ReturnsAsync([Row("R1", "https://app.selise.club", itemId: "selise")]);
            repos.Setup(r => r.CheckRepoCustomDomainAsync(It.IsAny<string>())).Returns(Task.CompletedTask);
            repos.InSequence(sequence).Setup(r => r.InsertRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<RepoCustomDomain>>())).Returns(Task.CompletedTask);
            repos.InSequence(sequence).Setup(r => r.UpdateRepoCustomDomainsAsync("R1", It.IsAny<IReadOnlyList<string>>()))
                .ReturnsAsync(new BulkOperationSummary { MatchedCount = 1, ModifiedCount = 1, IsAcknowledged = true });
            repos.InSequence(sequence).Setup(r => r.DeleteRepoCustomDomainsAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.Single() == "selise")))
                .Returns(Task.CompletedTask);
            _f.TenantLookup.Setup(t => t.GetProjectAsync(P)).ReturnsAsync(new Tenant { DbConnectionString = null!, JwtTokenParameters = null!, TenantId = P, Applications = [new() { Domain = "https://web.example.com", IsDomainVerified = true }] });
            var service = new global::Devops.DomainService.Deployment.Services.RepoCustomDomainService(
                new global::Devops.DomainService.Validators.RepoDomainUpdateValidator(_f.Config), repos.Object, _f.TenantLookup.Object,
                _f.CustomDomainLogger, _f.Notification.Object);

            ShouldBeSaved(await service.UpdateAsync(new RepoDomainUpdateRequest { ProjectEnv = "prod", repoWithDomains = [List("R1", "web.example.com")] }));

            repos.Verify(r => r.DeleteRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()), Times.Once);
        }

        // Example 15, C11: the update throws after the reservation was inserted.
        [Fact]
        public async Task UpdateThrows_DeletesTheNewRows_Notifies_AndHidesTheException()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Callback(() => _order.Add("update"))
                .ThrowsAsync(new MongoException("primary db-secret-host stepped down"));

            var result = await Save(List("R1", "app.selise.club", "web.example.com"));

            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().Be("Something went wrong.");
            result.Errors.Should().BeNullOrEmpty();
            _order.Should().Equal("insert", "update", "delete");
            _deleted.Single().Should().BeEquivalentTo(_inserted.Select(r => r.ItemId));
            _inserted.Should().NotBeEmpty();
            _notified.Should().Equal("release-custom-domain-failed");
            _f.CustomDomainLogger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Exception is MongoException);
        }

        [Fact]
        public async Task UpdateNotAcknowledged_IsTheSameAsAThrow()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .ReturnsAsync(new BulkOperationSummary { IsAcknowledged = false });

            var result = await Save(List("R1", "app.selise.club", "web.example.com"));

            result.Message.Should().Be("Something went wrong.");
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().NotContain("acknowledged");
            _deleted.Single().Should().BeEquivalentTo(_inserted.Select(r => r.ItemId));
            _notified.Should().Equal("release-custom-domain-failed");
        }

        [Fact]
        public async Task InsertThrows_TriesToDeleteWhatItMayHaveInserted_AndNotifies()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.InsertRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<RepoCustomDomain>>()))
                .Callback<IReadOnlyCollection<RepoCustomDomain>>(rows => _inserted.AddRange(rows))
                .ThrowsAsync(new MongoException("insert failed"));

            var result = await Save(List("R1", "app.selise.club", "web.example.com"));

            result.Message.Should().Be("Something went wrong.");
            _f.RepoRepo.Verify(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
            _deleted.Single().Should().BeEquivalentTo(_inserted.Select(r => r.ItemId));
            _notified.Should().Equal("release-custom-domain-failed");
        }

        [Fact]
        public async Task CompensationDeleteFails_IsLogged_AndTheAnswerStaysSomethingWentWrong()
        {
            Arrange(R1());
            _f.RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .ThrowsAsync(new MongoException("update failed"));
            _f.RepoRepo.Setup(r => r.DeleteRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()))
                .ThrowsAsync(new MongoException("delete failed"));

            var result = await Save(List("R1", "app.selise.club", "web.example.com"));

            result.Message.Should().Be("Something went wrong.");
            _f.CustomDomainLogger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(2);
            _notified.Should().Equal("release-custom-domain-failed");
        }

        // A repository deleted or archived between the checks and the update: R5, its new rows backed out, no notification.
        [Fact]
        public async Task UpdateMatchesNothing_IsR5_AndBacksOutItsNewRows()
        {
            Arrange(R1(), [Row("R1", "https://app.selise.club", itemId: "selise")]);
            _f.RepoRepo.Setup(r => r.UpdateRepoCustomDomainsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .ReturnsAsync(new BulkOperationSummary { RequestedCount = 1, MatchedCount = 0, ModifiedCount = 0, IsAcknowledged = true });

            var result = await Save(List("R1", "web.example.com"));

            result.IsSuccess.Should().BeFalse();
            result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            result.Message.Should().Be("Custom domains not saved.");
            result.Errors.Should().Equal(new Dictionary<string, string> { ["repoWithDomains"] = "Repository R1 was not found in this project." });
            _deleted.Should().ContainSingle().Which.Should().BeEquivalentTo(_inserted.Select(r => r.ItemId));
            _deleted.Single().Should().NotContain("selise", "the old rows are not freed when nothing was updated");
            _notified.Should().BeEmpty();
        }

        // Spec §6.5: the repository is already correct, so a failing free of dropped rows is still a success.
        [Fact]
        public async Task DroppedRowDeleteFails_IsStillASuccess_AndLogged()
        {
            Arrange(R1(), [Row("R1", "https://app.selise.club", itemId: "selise")]);
            _f.RepoRepo.Setup(r => r.DeleteRepoCustomDomainsAsync(It.IsAny<IReadOnlyCollection<string>>()))
                .ThrowsAsync(new MongoException("delete failed"));

            ShouldBeSaved(await Save(List("R1", "web.example.com")));

            _notified.Should().BeEmpty();
            _f.CustomDomainLogger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("R1"));
        }

        // ---- GetUsageAsync (H11, H12, C17, P4) ----

        [Fact]
        public async Task GetUsage_InUse_ReturnsTheFirstRepository()
        {
            _f.RepoRepo.Setup(r => r.FindRepoCustomDomainsByHostAsync(P, "app.townsquare11.com"))
                .ReturnsAsync([Row("R1", "HTTPS://App.townsquare11.com/")]);
            _f.RepoRepo.Setup(r => r.GetRepo("R1", P)).ReturnsAsync(R1("https://app.selise.club", "https://app.townsquare11.com"));

            (await _f.CustomDomainService().GetUsageAsync(P, "app.townsquare11.com"))
                .Should().Be(new RepoCustomDomainUsage(true, "R1", "org/app"));
        }

        [Fact]
        public async Task GetUsage_LegacySingleField_Counts()
        {
            _f.RepoRepo.Setup(r => r.FindRepoCustomDomainsByHostAsync(P, "app.selise.club")).ReturnsAsync([Row("R1", "app.selise.club")]);
            _f.RepoRepo.Setup(r => r.GetRepo("R1", P)).ReturnsAsync(R1());

            (await _f.CustomDomainService().GetUsageAsync(P, "app.selise.club")).InUse.Should().BeTrue();
        }

        [Fact]
        public async Task GetUsage_NoRows_IsNotInUse_WithoutAnyRepositoryRead()
        {
            _f.RepoRepo.Setup(r => r.FindRepoCustomDomainsByHostAsync(P, "app.example.com")).ReturnsAsync([]);

            (await _f.CustomDomainService().GetUsageAsync(P, "app.example.com")).Should().Be(RepoCustomDomainUsage.NotInUse);
            _f.RepoRepo.Verify(r => r.GetRepo(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        // Example 17: rows of an archived repository (GetRepo null), or a host the repository dropped, never count.
        [Fact]
        public async Task GetUsage_ArchivedOrDropped_IsNotInUse()
        {
            _f.RepoRepo.Setup(r => r.FindRepoCustomDomainsByHostAsync(P, "app.townsquare11.com"))
                .ReturnsAsync([Row("archived", "https://app.townsquare11.com"), Row("dropped", "https://app.townsquare11.com")]);
            _f.RepoRepo.Setup(r => r.GetRepo("archived", P)).ReturnsAsync((Repo)null);
            _f.RepoRepo.Setup(r => r.GetRepo("dropped", P)).ReturnsAsync(R1("https://web.example.com"));

            (await _f.CustomDomainService().GetUsageAsync(P, "app.townsquare11.com")).Should().Be(RepoCustomDomainUsage.NotInUse);
        }

        // P4: one reservation query, then one repository read per distinct repository, in reservation order, only in P.
        [Fact]
        public async Task GetUsage_OneQuery_OneReadPerDistinctRepo_StopsAtTheFirstMatch()
        {
            _f.RepoRepo.Setup(r => r.FindRepoCustomDomainsByHostAsync(P, "app.townsquare11.com")).ReturnsAsync(
            [
                Row("gone", "https://app.townsquare11.com"),
                Row("gone", "app.townsquare11.com"),
                Row("", "https://app.townsquare11.com"),
                Row("R1", "https://app.townsquare11.com"),
                Row("R9", "https://app.townsquare11.com"),
            ]);
            _f.RepoRepo.Setup(r => r.GetRepo("gone", P)).ReturnsAsync((Repo)null);
            _f.RepoRepo.Setup(r => r.GetRepo("R1", P)).ReturnsAsync(R1("https://app.townsquare11.com"));

            (await _f.CustomDomainService().GetUsageAsync(P, "app.townsquare11.com")).RepoId.Should().Be("R1");

            _f.RepoRepo.Verify(r => r.FindRepoCustomDomainsByHostAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            _f.RepoRepo.Verify(r => r.GetRepo("gone", P), Times.Once);
            _f.RepoRepo.Verify(r => r.GetRepo("R1", P), Times.Once);
            _f.RepoRepo.Verify(r => r.GetRepo("R9", It.IsAny<string>()), Times.Never);
            _f.RepoRepo.Verify(r => r.GetRepo(It.IsAny<string>(), It.Is<string>(p => p != P)), Times.Never);
            _f.RepoRepo.Verify(r => r.GetRepo("", It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task GetUsage_DatabaseError_Throws()
        {
            _f.RepoRepo.Setup(r => r.FindRepoCustomDomainsByHostAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ThrowsAsync(new MongoException("down"));

            await FluentActions.Awaiting(() => _f.CustomDomainService().GetUsageAsync(P, "app.example.com"))
                .Should().ThrowAsync<MongoException>();
        }
    }
}
