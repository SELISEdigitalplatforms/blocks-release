using BlocksTemplate.Api.Hubs;
using Blocks.Genesis;
using Blocks.Secrets;
using Devops.DomainService;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Shared.Utilities;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

var serviceName = "blocks-release-api";
var vaultType = ResolveVaultType();
var secret = await ApplicationConfigurations.ConfigureLogAndSecretsAsync(serviceName, vaultType);
var cloudBuildSecret = await CloudBuildSecret.ProcessBlocksSecret(vaultType);
var builder = WebApplication.CreateBuilder(args);
ApplicationConfigurations.ConfigureApiEnv(builder, args);
builder.Configuration.AddKeyValueConfiguration(secret, "blocks-secret-release");

ApplicationConfigurations.ConfigureServices(builder.Services, CloudBuildConstants.GetApiMessageConfiguration(secret.MessageConnectionString));

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 15 * 1024 * 1024; // 15 MB
});

var services = builder.Services;

services.AddHttpClient();
services.AddHealthChecks();

// serviceName ("blocks-os-api") is used for log/metric/trace collections, but the
// IDP issues tokens whose service_access claim grants the canonical service name
// "blocks-os". Genesis 10's HasServiceAccess check requires an exact match, so the
// service-access resource name is set explicitly to "blocks-os" to accept those tokens.
ApplicationConfigurations.ConfigureApi(services, serviceName, serviceAccessResourceName: "blocks-release");

builder.Services.Configure<MvcOptions>(options =>
{
    // Turns secret-domain exceptions into status codes. Registered here rather than inside
    // Blocks.Secrets so the package stays usable from workers with no HTTP pipeline. It handles
    // only the five SecretException subtypes and leaves every other exception alone, so no
    // existing controller's error behaviour changes.
    options.Filters.Add<SecretExceptionFilter>();
    // A system schema's validation rules refusing a save (repos): 400 with the failed properties.
    options.Filters.Add<Api.Middleware.DataValidationExceptionFilter>();
});

// Scoped internally: these read the request-scoped BlocksContext. The Key Vault client behind
// them is a lazily-constructed singleton, so registering this does not require a reachable vault
// at startup - only a request that actually touches a secret does.
services.AddBlocksSecrets();

var wwwrootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(wwwrootPath);

ApplyFrontendRuntimeSettings(builder.Configuration, wwwrootPath);

// Swagger is registered by ApplicationConfigurations from the "SwaggerOptions"
// config section (see ConfigureApiEnv -> ConfigureServices -> ConfigureMiddleware),
// mirroring the blocks-idp setup. No manual AddBlocksSwagger call is needed here.

services.AddSignalR().AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
});

services.RegisterApplicationServices(cloudBuildSecret);

// Replace the Null implementation registered by the domain service with the
// real SignalR-backed hub service so notifications actually reach connected clients.
services.AddSingleton<IDeploymentHubService, DeploymentHubService>();

// Billing in-process, after Genesis and the domain: builds, deploys and custom domains are checked with billing
// (release.build.start, release.deploy, release.custom-domain.add) on the root tenant's database, when Billing:Enabled is true. Without that setting
// nothing of billing is registered and every check proceeds.
Api.Billing.ApiBillingRegistration.AddReleaseBilling(services, builder.Configuration);

var app = builder.Build();

// Billing's start-up; a failure is logged and the Api still serves (billing checks then fail open).
await Api.Billing.ApiBillingRegistration.StartReleaseBillingAsync(app.Services);

// The CSP origins come from configuration (FrontendRuntime + Csp:Extra*), not from a
// compiled-in host list -- see Api.Security.ContentSecurityPolicy.
var contentSecurityPolicy = Api.Security.ContentSecurityPolicy.Build(app.Configuration);
app.UseMiddleware<Api.Middleware.SecurityHeadersMiddleware>(
    contentSecurityPolicy, Api.Security.StyleNonce.CreateWithRandomKey());

app.MapHub<DeploymentLogHub>("/deploymentHub");

// The SPA shell carries the response's style nonce (meta[name=csp-nonce]), so it is rendered
// rather than sent verbatim. Read after ApplyFrontendRuntimeSettings filled the runtime
// placeholders.
var indexHtml = Path.Combine(app.Environment.WebRootPath ?? "", "index.html");
var indexHtmlTemplate = File.Exists(indexHtml)
    ? await File.ReadAllTextAsync(indexHtml).ConfigureAwait(false)
    : null;

if (indexHtmlTemplate is not null)
{
    // "/" and "/index.html" would otherwise be served verbatim by the static file
    // middleware, with the nonce placeholder still in them.
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value;
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && (path is "/" or "" || string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase)))
        {
            await WriteSpaShell(context, indexHtmlTemplate).ConfigureAwait(false);
            return;
        }

        await next().ConfigureAwait(false);
    });
}

app.UseDefaultFiles();
app.UseStaticFiles();

// Fallback to the SPA shell for React routing (non-API, non-file routes).
if (indexHtmlTemplate is not null)
{
    app.MapFallback(context => WriteSpaShell(context, indexHtmlTemplate));
}

ApplicationConfigurations.ConfigureMiddleware(app);

await app.RunAsync();

static async Task WriteSpaShell(HttpContext context, string indexHtmlTemplate)
{
    // Same methods the static file fallback answered before; anything else is not a page.
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var nonce = (string)context.Items[Api.Middleware.SecurityHeadersMiddleware.StyleNonceItemKey]!;
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.WriteAsync(Api.Security.ContentSecurityPolicy.RenderIndex(indexHtmlTemplate, nonce))
        .ConfigureAwait(false);
}

static VaultType ResolveVaultType()
{
    var configuredVaultType = Environment.GetEnvironmentVariable("BLOCKS_VAULT_TYPE");
    if (!string.IsNullOrWhiteSpace(configuredVaultType) &&
        Enum.TryParse<VaultType>(configuredVaultType, true, out var parsedVaultType))
    {
        return parsedVaultType;
    }

    var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ??
                      Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");

    return string.Equals(environment, "Development", StringComparison.OrdinalIgnoreCase)
        ? VaultType.OnPrem
        : VaultType.Azure;
}

static void ApplyFrontendRuntimeSettings(IConfiguration configuration, string webRootPath)
{
    // ACTIVE path: read frontend runtime values from the "FrontendRuntime" section in
    // appsettings.{Environment}.json. Standard .NET config layering still applies, so
    // env vars named "FrontendRuntime__BLOCKS_*" override individual keys at deploy time.
    var section = configuration.GetSection("FrontendRuntime");
    var replacements = new Dictionary<string, string?>
    {
        ["__BLOCKS_API_BASE_URL__"] = section["BLOCKS_API_BASE_URL"],
        ["__BLOCKS_X_BLOCKS_KEY__"] = section["BLOCKS_X_BLOCKS_KEY"],
        ["__BLOCKS_ROLLBAR_CLIENT_TOKEN__"] = section["BLOCKS_ROLLBAR_CLIENT_TOKEN"],
        ["__BLOCKS_ROLLBAR_ENV__"] = section["BLOCKS_ROLLBAR_ENV"],
        ["__BLOCKS_GOOGLE_SITE_KEY__"] = section["BLOCKS_GOOGLE_SITE_KEY"],
        ["__BLOCKS_CONSTRUCT_URL__"] = section["BLOCKS_CONSTRUCT_URL"],
        ["__BLOCKS_GITHUB_SSO_CLIENT_ID__"] = section["BLOCKS_GITHUB_SSO_CLIENT_ID"],
        ["__BLOCKS_APP_URL__"] = section["BLOCKS_APP_URL"],
        ["__BLOCKS_IDP_BASE_URL__"] = section["BLOCKS_IDP_BASE_URL"],
        ["__BLOCKS_OS_URL__"] = section["BLOCKS_OS_URL"],
        ["__BLOCKS_OIDC_CLIENT_ID__"] = section["BLOCKS_OIDC_CLIENT_ID"],
        ["__BLOCKS_BASE_DOMAIN__"] = section["BLOCKS_BASE_DOMAIN"],
        ["__BLOCKS_IAM_BASE_URL__"] = section["BLOCKS_IAM_BASE_URL"],
        ["__BLOCKS_IAM_CALLBACK_URL__"] = section["BLOCKS_IAM_CALLBACK_URL"],
        ["__BLOCKS_LOCALIZATION_BASE_URL__"] = section["BLOCKS_LOCALIZATION_BASE_URL"],
        ["__BLOCKS_LOCALIZATION_CALLBACK_URL__"] = section["BLOCKS_LOCALIZATION_CALLBACK_URL"],
        ["__BLOCKS_AGENTS_BASE_URL__"] = section["BLOCKS_AGENTS_BASE_URL"],
        ["__BLOCKS_AGENTS_CALLBACK_URL__"] = section["BLOCKS_AGENTS_CALLBACK_URL"],
        ["__BLOCKS_DATA_BASE_URL__"] = section["BLOCKS_DATA_BASE_URL"],
        ["__BLOCKS_DATA_CALLBACK_URL__"] = section["BLOCKS_DATA_CALLBACK_URL"],
        ["__BLOCKS_OS_BASE_URL__"] = section["BLOCKS_OS_BASE_URL"],
        ["__BLOCKS_OS_CALLBACK_URL__"] = section["BLOCKS_OS_CALLBACK_URL"],
        ["__BLOCKS_UTILITIES_BASE_URL__"] = section["BLOCKS_UTILITIES_BASE_URL"],
        ["__BLOCKS_UTILITIES_CALLBACK_URL__"] = section["BLOCKS_UTILITIES_CALLBACK_URL"],
        ["__BLOCKS_LOGIC_BASE_URL__"] = section["BLOCKS_LOGIC_BASE_URL"],
        ["__BLOCKS_LOGIC_CALLBACK_URL__"] = section["BLOCKS_LOGIC_CALLBACK_URL"],
        ["__BLOCKS_MONITOR_BASE_URL__"] = section["BLOCKS_MONITOR_BASE_URL"],
        ["__BLOCKS_MONITOR_CALLBACK_URL__"] = section["BLOCKS_MONITOR_CALLBACK_URL"],
        ["__BLOCKS_RELEASE_BASE_URL__"] = section["BLOCKS_RELEASE_BASE_URL"],
        ["__BLOCKS_RELEASE_CALLBACK_URL__"] = section["BLOCKS_RELEASE_CALLBACK_URL"],
        ["__BLOCKS_STUDIO_BASE_URL__"] = section["BLOCKS_STUDIO_BASE_URL"],
        ["__BLOCKS_STUDIO_CALLBACK_URL__"] = section["BLOCKS_STUDIO_CALLBACK_URL"],
        ["__BLOCKS_IAM_CLIENT_ID__"] = section["BLOCKS_IAM_CLIENT_ID"],
        ["__BLOCKS_DATA_CLIENT_ID__"] = section["BLOCKS_DATA_CLIENT_ID"],
        ["__BLOCKS_LOCALIZATION_CLIENT_ID__"] = section["BLOCKS_LOCALIZATION_CLIENT_ID"],
        ["__BLOCKS_AGENTS_CLIENT_ID__"] = section["BLOCKS_AGENTS_CLIENT_ID"],
        ["__BLOCKS_OS_CLIENT_ID__"] = section["BLOCKS_OS_CLIENT_ID"],
        ["__BLOCKS_UTILITIES_CLIENT_ID__"] = section["BLOCKS_UTILITIES_CLIENT_ID"],
        ["__BLOCKS_LOGIC_CLIENT_ID__"] = section["BLOCKS_LOGIC_CLIENT_ID"],
        ["__BLOCKS_MONITOR_CLIENT_ID__"] = section["BLOCKS_MONITOR_CLIENT_ID"],
        ["__BLOCKS_RELEASE_CLIENT_ID__"] = section["BLOCKS_RELEASE_CLIENT_ID"],
        ["__BLOCKS_STUDIO_CLIENT_ID__"] = section["BLOCKS_STUDIO_CLIENT_ID"],
        ["__BLOCKS_ALLOWED_SERVICES__"] = section["BLOCKS_ALLOWED_SERVICES"],
    };

    var files = Directory.EnumerateFiles(webRootPath, "*", SearchOption.AllDirectories)
        .Where(path =>
        {
            var ext = Path.GetExtension(path);
            return ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".css", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
        });
    Console.WriteLine("Replacing Index html");
    foreach (var filePath in files)
    {
        var content = File.ReadAllText(filePath);
        var updated = content;

        foreach (var (token, value) in replacements)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                updated = updated.Replace(token, value, StringComparison.Ordinal);
            }
        }

        if (!ReferenceEquals(content, updated) && !content.Equals(updated, StringComparison.Ordinal))
        {
            File.WriteAllText(filePath, updated);
        }
    }
}
