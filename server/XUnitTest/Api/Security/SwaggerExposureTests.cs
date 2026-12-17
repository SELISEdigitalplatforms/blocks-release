using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace XUnitTest.Api.Security;

/// <summary>
/// Genesis serves /swagger only when the "SwaggerOptions" section is configured. Deployed hosts
/// (dev, stg, prod) must not publish the API description, so the section lives only in
/// appsettings.Development.json, the local run.
/// </summary>
public class SwaggerExposureTests
{
    [Theory]
    [InlineData(null)] // prod: Production has no file of its own
    [InlineData("dev")]
    [InlineData("stg")]
    public void DeployedHostHasNoSwaggerOptions(string? environment)
    {
        var builder = new ConfigurationBuilder().AddJsonFile(ApiFile("appsettings.json"), optional: false);
        if (environment is not null)
        {
            builder.AddJsonFile(ApiFile($"appsettings.{environment}.json"), optional: false);
        }

        builder.Build().GetSection("SwaggerOptions").Exists().Should().BeFalse();
    }

    [Fact]
    public void LocalRunKeepsSwagger()
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(ApiFile("appsettings.json"), optional: false)
            .AddJsonFile(ApiFile("appsettings.Development.json"), optional: false)
            .Build();

        config["SwaggerOptions:EndpointUrl"].Should().Be("v1/swagger.json");
    }

    // The test output's appsettings files are the Worker's, so read the API's from source.
    private static string ApiFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Api", name);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException($"server/Api/{name} not found above the test output.");
    }
}
