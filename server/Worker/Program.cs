using Blocks.Extensions.DependencyInjection;
using Blocks.Genesis;
using Blocks.Secrets;
using Devops.DomainService;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Utilities;
using Devops.DomainService.Shared.Models;
using Worker;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Worker.BuildUsage;
using Worker.Configuration;
using Worker.Consumers;
using Worker.Polling;

const string _serviceName = "blocks-release-worker";

var vaultType = ApplicationConfigurations.ResolveVaultType();
var secret = await ApplicationConfigurations.ConfigureLogAndSecretsAsync(_serviceName, vaultType);
var cloudBuildSecret = await CloudBuildSecret.ProcessBlocksSecret(vaultType);

var host = CreateHostBuilder(args).Build();
await StartBillingAsync(host.Services);
await host.RunAsync();

IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
        .ConfigureAppConfiguration((context, builder) =>
        {
            // ApplicationConfigurations.ConfigureWorkerEnv(builder, args);
            builder.AddKeyValueConfiguration(secret, "blocks-secret-release");
        })
        .ConfigureServices((context, services) =>
        {
            services.AddHttpClient();

            services.Configure<VerioSystemSettings>(services.BuildServiceProvider().GetRequiredService<IConfiguration>().GetSection("VerioSystemSettings"));

            services.AddHostedService<PeriodicPingBackgroundService>();

            services.RegisterApplicationServices(cloudBuildSecret);

            // The teardown path soft-deletes an archived repository's secret. That delete is
            // metadata-only, so this needs no Key Vault permission - but the value store is a
            // constructor dependency of the secret service and reads KeyVault__KeyVaultUrl when it
            // is first built, so the variable has to be present in the worker's environment.
            services.AddBlocksSecrets();

            // Follows PipelineRuns outside the queue handler (see BuildLogPollRunner). Registered before
            // ConfigureWorker, so on shutdown the message worker stops receiving before unfinished follows are
            // queued again (hosted services stop in reverse order).
            services.AddSingleton(sp => new BuildLogPollRunner(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IMessageClient>(),
                sp.GetRequiredService<ILogger<BuildLogPollRunner>>(),
                BuildLogPollRunner.ReadMaxConcurrentPolls(sp.GetRequiredService<IConfiguration>())));
            services.AddSingleton<IBuildLogPollRunner>(sp => sp.GetRequiredService<BuildLogPollRunner>());
            services.AddHostedService(sp => sp.GetRequiredService<BuildLogPollRunner>());

            services.AddSingleton<IConsumer<PostBuildQueue>, PostBuildConsumer>();
            services.AddSingleton<IConsumer<LogNotificationQueue>, LogNotificationConsumer>();
            services.AddSingleton<IConsumer<ProjectDeleteQueue>, ProjectDeleteConsumer>();

            var workerMessageConfig = CloudBuildConstants.GetWorkerMessageConfiguration(secret.MessageConnectionString);
            ApplicationConfigurations.ConfigureWorker(services, workerMessageConfig);

            // Billing in-process, after Genesis (it needs Genesis's IDbContextProvider): each finished build's minutes are
            // reported to billing on the root tenant's database, when Billing:Enabled is true. Without that setting billing
            // is not registered and builds report nothing (IBuildUsageReporter stays the no-op).
            if (BillingEnabled(context.Configuration))
            {
                // Completes synchronously (registrations only); ConfigureServices has no async overload.
                services.RegisterBlocksBillingServicesAsync(context.Configuration).GetAwaiter().GetResult();
                services.Replace(ServiceDescriptor.Scoped<IBuildUsageReporter, BillingBuildUsageReporter>());
            }
        });

static bool BillingEnabled(IConfiguration configuration) => bool.TryParse(configuration["Billing:Enabled"], out var enabled) && enabled;

// Billing's start-up (MongoDB ping, transactions, the test and live workspaces), once after the host is built. A failure is
// logged and the Worker still starts: billing must never stop builds; usage reports then fail and are logged per build.
static async Task StartBillingAsync(IServiceProvider services)
{
    var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Worker.Billing");
    if (!BillingEnabled(services.GetRequiredService<IConfiguration>()))
    {
        logger.LogWarning("Billing:Enabled is not true: build usage is not reported to billing.");
        return;
    }
    try
    {
        await services.StartBlocksBillingAsync();
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Billing start-up failed: build usage reports may fail until it is fixed.");
    }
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
