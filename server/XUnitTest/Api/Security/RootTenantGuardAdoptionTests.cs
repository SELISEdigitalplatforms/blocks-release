using System.Reflection;
using Api.Controllers;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace XUnitTest.Api.Security;

/// <summary>
/// Genesis' root tenant guard refuses a root tenant token that is not an impersonation (a console user's own sign-in,
/// or a root client credential) on every endpoint not marked <see cref="RootConsoleApiAttribute"/>.
/// </summary>
/// <remarks>
/// No Release endpoint is marked: the console calls Release only from inside a project, with the token impersonated
/// into it, and the CLI, Studio and the agents' MCP tools call it with a project's token too. The console and profile
/// pages make no Release call. These tests run the real guard, in Enforce, on each real action's own metadata.
/// </remarks>
public sealed class RootTenantGuardAdoptionTests : IDisposable
{
    private const string RootTenant = "root-tenant";
    private const string ProjectTenant = "project-tenant";

    public void Dispose() => BlocksContext.SetContext(null);

    private static IReadOnlyList<Type> Controllers() => typeof(AuthController).Assembly.GetTypes()
        .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
        .ToList();

    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName);

    /// <summary>Every action a signed-in caller reaches: those carrying authorization metadata.</summary>
    public static TheoryData<string> SignedInActions()
    {
        var data = new TheoryData<string>();
        foreach (var controller in Controllers())
        {
            foreach (var action in Actions(controller).Where(a => RequiresSignIn(controller, a)))
            {
                data.Add($"{controller.Name}.{action.Name}");
            }
        }

        return data;
    }

    [Fact]
    public void No_Release_endpoint_is_opened_to_a_plain_root_token()
    {
        var controllers = Controllers();
        controllers.Should().NotBeEmpty();

        controllers.Where(c => c.GetCustomAttribute<RootConsoleApiAttribute>() != null).Should().BeEmpty();
        controllers.SelectMany(c => Actions(c).Where(a => a.GetCustomAttribute<RootConsoleApiAttribute>() != null)
                .Select(a => $"{c.Name}.{a.Name}"))
            .Should().BeEmpty("no console page calls Release with the console user's own root sign-in");
    }

    [Fact]
    public void Every_controller_action_is_covered_by_the_signed_in_theory()
    {
        // Guards the theory against an empty or shrinking list: the signed-in actions are the ones the guard decides.
        SignedInActions().Should().HaveCountGreaterThan(25);
    }

    [Theory]
    [MemberData(nameof(SignedInActions))]
    public async Task A_plain_root_token_is_refused(string action)
    {
        var (status, body, reached) = await RunGuardAsync(action, PlainRoot());

        reached.Should().BeFalse();
        status.Should().Be(StatusCodes.Status403Forbidden);
        body.Should().Contain("Root_Tenant_Token_Not_Allowed");
    }

    [Theory]
    [MemberData(nameof(SignedInActions))]
    public async Task A_root_client_credential_is_refused(string action)
    {
        var (status, _, reached) = await RunGuardAsync(action, Context(RootTenant, RootTenant, userId: null, impersonated: false, clientId: "client-1"));

        reached.Should().BeFalse();
        status.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [MemberData(nameof(SignedInActions))]
    public async Task A_token_impersonated_into_a_project_is_untouched(string action)
    {
        // The console sends the root tenant as the request tenant inside a project too; the token is the project's.
        var (_, _, reached) = await RunGuardAsync(action, Context(ProjectTenant, RootTenant, userId: "u-1", impersonated: true));

        reached.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(SignedInActions))]
    public async Task A_project_token_is_untouched(string action)
    {
        var (_, _, reached) = await RunGuardAsync(action, Context(ProjectTenant, ProjectTenant, userId: "u-1", impersonated: false));

        reached.Should().BeTrue();
    }

    [Fact]
    public void No_Release_endpoint_is_marked_AllowAnonymous()
    {
        // [AllowAnonymous] is the only thing the guard leaves alone. The one such endpoint, the internal
        // DeploymentHub broadcast, was removed with the unused deployment hub.
        Controllers()
            .SelectMany(c => Actions(c)
                .Where(a => MetadataOf(c, a).OfType<IAllowAnonymous>().Any())
                .Select(a => $"{c.Name}.{a.Name}"))
            .Should().BeEmpty("an anonymous endpoint would skip both sign-in and the root tenant guard");
    }

    // ---------- the real guard on a real action's metadata ----------

    private static bool RequiresSignIn(Type controller, MethodInfo action)
    {
        var metadata = MetadataOf(controller, action);
        return metadata.OfType<IAuthorizeData>().Any() && !metadata.OfType<IAllowAnonymous>().Any();
    }

    private static object[] MetadataOf(Type controller, MethodInfo action) =>
        [.. controller.GetCustomAttributes(inherit: true), .. action.GetCustomAttributes(inherit: true)];

    private static async Task<(int Status, string Body, bool Reached)> RunGuardAsync(string action, BlocksContext caller)
    {
        var parts = action.Split('.');
        var controller = Controllers().Single(c => c.Name == parts[0]);
        var method = Actions(controller).Single(m => m.Name == parts[1]);

        var tenants = new Mock<ITenants>();
        tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(TenantOf(RootTenant, isRoot: true));
        tenants.Setup(t => t.GetTenantByID(ProjectTenant)).Returns(TenantOf(ProjectTenant, isRoot: false));

        var reached = false;
        var guard = new RootTenantGuardMiddleware(
            _ => { reached = true; return Task.CompletedTask; },
            tenants.Object,
            NullLogger<RootTenantGuardMiddleware>.Instance,
            new RootTenantGuardSettings(RootTenantGuardMode.Enforce, "test"));

        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(MetadataOf(controller, method)), action));
        BlocksContext.SetContext(caller);

        await guard.InvokeAsync(context);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, body, reached);
    }

    private static Tenant TenantOf(string tenantId, bool isRoot) => new()
    {
        TenantId = tenantId,
        IsRootTenant = isRoot,
        DbConnectionString = string.Empty,
        JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
    };

    private static BlocksContext PlainRoot() => Context(RootTenant, RootTenant, userId: "u-1", impersonated: false);

    private static BlocksContext Context(string tenantId, string requestTenantId, string? userId, bool impersonated, string? clientId = null) =>
        BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: userId, isAuthenticated: true,
            requestUri: "https://test", organizationId: "default", expireOn: DateTime.UtcNow.AddHours(1),
            email: null, permissions: null, userName: null, phoneNumber: null, displayName: null,
            oauthToken: null, originalTenantId: requestTenantId, applicationDomain: "test",
            impersonated: impersonated, clientId: clientId);
}
