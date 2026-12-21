using Blocks.Genesis;
using Blocks.Secrets;
using Devops.DomainService;
using Devops.DomainService.AnalyticsTool.Models;
using Devops.DomainService.Deployment.Interfaces;
using Devops.DomainService.Deployment.Services;
using Devops.DomainService.Shared.Utilities;
using Devops.DomainService.Shared.Models;
using Worker;
using Worker.Configuration;
using Worker.Consumers;
using Worker.Polling;

const string _serviceName = "blocks-release-worker";

var vaultType = ApplicationConfigurations.ResolveVaultType();
var secret = await ApplicationConfigurations.ConfigureLogAndSecretsAsync(_serviceName, vaultType);
var cloudBuildSecret = await CloudBuildSecret.ProcessBlocksSecret(vaultType);

await CreateHostBuilder(args).Build().RunAsync();

IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
        .ConfigureAppConfiguration((context, builder) =>
        {
            // ApplicationConfigurations.ConfigureWorkerEnv(builder, args);
            builder.AddKeyValueConfiguration(secret, "blocks-secret-release");
        })
        .ConfigureServices((services) =>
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
        });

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
