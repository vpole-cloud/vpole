using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MongoDB;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Pole.AppHost.MongoDb;
using Xunit;

namespace Pole.Tests.AppHost.Integration;

public sealed class AppHostProfileGraphTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("MongoDB", false)]
    [InlineData("MongoDB", true)]
    public async Task Mongo_profile_retains_server_express_replica_parameters_references_and_waits(
        string? profile,
        bool e2e)
    {
        await using var builder = await AppHostTestGraph.CreateAsync(profile, null, e2e);
        await using var application = await builder.BuildAsync();
        var server = Assert.Single(builder.Resources.OfType<MongoDBServerResource>());
        var replica = Assert.Single(builder.Resources.OfType<MongoReplicaSetResource>());
        Assert.Single(builder.Resources.OfType<MongoExpressContainerResource>());
        Assert.Equal("pole-mongo", server.Name);
        Assert.Equal("pole-database", replica.Name);
        Assert.Contains(builder.Resources, resource => resource.Name == "mongo-username");
        Assert.Contains(builder.Resources, resource => resource.Name == "mongo-password");
        var api = builder.CreateResourceBuilder<ProjectResource>("pole-server").Resource;
        var environment = await AppHostTestGraph.EnvironmentAsync(
            api,
            DistributedApplicationOperation.Publish,
            application.Services);
        Assert.Contains("ConnectionStrings__pole-mongo", environment.Keys);
        Assert.Contains("ConnectionStrings__pole-database", environment.Keys);
        Assert.DoesNotContain("Database__FilePath", environment.Keys);
        Assert.Equal("MongoDB", environment["Pole__Profile"]);
        var waits = api.Annotations
            .OfType<WaitAnnotation>()
            .Where(wait => wait.WaitType == WaitType.WaitUntilHealthy)
            .Select(wait => wait.Resource.Name)
            .ToArray();
        var graphEvidence = new
        {
            profile = profile ?? "default", e2e,
            resources = builder.Resources.Select(resource => new { resource.Name, type = resource.GetType().Name }),
            waits = api.Annotations
                .OfType<WaitAnnotation>()
                .Select(wait => new { resource = wait.Resource.Name, type = wait.WaitType.ToString() }),
            environmentKeys = environment.Keys.Order(StringComparer.Ordinal),
        };
        var graphDirectory = Path.Combine(AppHostTestGraph.RepositoryRoot, "bin", "apphost-profile-checks");
        Directory.CreateDirectory(graphDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(graphDirectory, $"graph-{profile ?? "default"}-{e2e}.json"),
            JsonSerializer.Serialize(graphEvidence, new JsonSerializerOptions { WriteIndented = true }));
        Assert.Contains("pole-database", waits);
        // Aspire includes the replica resource's Mongo parent wait in both models.
        Assert.Contains("pole-mongo", waits);
        Assert.Contains("pole-rabbitmq", waits);
        Assert.Equal(!e2e, waits.Contains("pole-keycloak", StringComparer.Ordinal));
        var endpoint = Assert.Single(server.Annotations.OfType<EndpointAnnotation>(), value => value.Name == "tcp");
        Assert.Equal(e2e ? null : 27017, endpoint.Port);
        Assert.Equal(
            e2e ? ContainerLifetime.Session : ContainerLifetime.Persistent,
            server.Annotations.OfType<ContainerLifetimeAnnotation>().Last().Lifetime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embedded_graph_omits_every_Mongo_resource_parameter_reference_and_wait(bool e2e)
    {
        var path = Path.Combine(AppHostTestGraph.RepositoryRoot, "bin", "profile-graph", "parent", "..", "pole.sqlite");
        await using var builder = await AppHostTestGraph.CreateAsync("Embedded", path, e2e);
        await using var application = await builder.BuildAsync();
        Assert.DoesNotContain(
            builder.Resources,
            resource => resource is MongoDBServerResource or MongoReplicaSetResource or MongoExpressContainerResource ||
                resource.Name.Contains("mongo", StringComparison.OrdinalIgnoreCase) ||
                resource.Name == "pole-database");
        var api = builder.CreateResourceBuilder<ProjectResource>("pole-server").Resource;
        var environment = await AppHostTestGraph.EnvironmentAsync(
            api,
            DistributedApplicationOperation.Publish,
            application.Services);
        Assert.Equal("Embedded", environment["Pole__Profile"]);
        Assert.Equal(Path.GetFullPath(path), environment["Database__FilePath"]);
        Assert.DoesNotContain(
            environment.Keys,
            key => key.Contains("mongo", StringComparison.OrdinalIgnoreCase) ||
                key == "ConnectionStrings__pole-database");
        Assert.DoesNotContain(
            api.Annotations.OfType<WaitAnnotation>(),
            wait => wait.Resource.Name.Contains("mongo", StringComparison.OrdinalIgnoreCase) ||
                wait.Resource.Name == "pole-database");
        Assert.DoesNotContain(
            api.Annotations.OfType<ResourceRelationshipAnnotation>(),
            relationship => relationship.Resource.Name.Contains("mongo", StringComparison.OrdinalIgnoreCase) ||
                relationship.Resource.Name == "pole-database");
        Assert.Contains(builder.Resources, resource => resource.Name == "pole-keycloak");
        Assert.Contains(builder.Resources, resource => resource.Name == "pole-rabbitmq");
        Assert.Contains(builder.Resources, resource => resource.Name == "frontend");
    }

    [Theory]
    [InlineData("Unknown", null, "Pole:Profile must be MongoDB or Embedded.")]
    [InlineData("0", null, "Pole:Profile must be MongoDB or Embedded.")]
    [InlineData("1", null, "Pole:Profile must be MongoDB or Embedded.")]
    [InlineData("2", null, "Pole:Profile must be MongoDB or Embedded.")]
    [InlineData("Embedded", null, "absolute durable Database:FilePath")]
    [InlineData("Embedded", "", "absolute durable Database:FilePath")]
    [InlineData("Embedded", "data/pole.sqlite", "absolute durable Database:FilePath")]
    public async Task Invalid_configuration_fails_before_constructing_resources(
        string profile,
        string? filePath,
        string expectedMessage)
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var unused = await AppHostTestGraph.CreateAsync(profile, filePath, true);
        });
        AssertConfigurationFailure(exception, expectedMessage);
    }

    [Fact]
    public async Task Embedded_rejects_a_directory_as_database_file()
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var unused = await AppHostTestGraph.CreateAsync(
                "Embedded",
                AppHostTestGraph.RepositoryRoot,
                true);
        });
        AssertConfigurationFailure(exception, "must name a file, not a directory");
    }

    private static void AssertConfigurationFailure(Exception exception, string expectedMessage)
    {
        var chain = new List<Exception>();
        for (var current = exception; current is not null; current = current.InnerException)
            chain.Add(current);
        Assert.Contains(
            chain,
            current => current is InvalidOperationException &&
                current.Message.Contains(expectedMessage, StringComparison.Ordinal));
    }
}

internal static class AppHostTestGraph
{
    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public static Task<IDistributedApplicationTestingBuilder> CreateAsync(
        string? profile,
        string? filePath,
        bool e2e)
    {
        var arguments = new List<string>
        {
            $"E2E:Enabled={e2e}",
            "Realtime:Enabled=false",
            "LocalSourceBuilds:Enabled=false",
            "Parameters:keycloak-username=graph-only",
            "Parameters:keycloak-password=graph-only-not-a-credential",
            "Parameters:rabbitmq-username=graph-only",
            "Parameters:rabbitmq-password=graph-only-not-a-credential",
            "Parameters:envelope-encryption-active-key-id=graph-only",
            "Parameters:envelope-encryption-active-key-version=1",
            $"Parameters:envelope-encryption-active-key-path={Path.Combine(RepositoryRoot, "bin", "unused-graph-key")}",
        };
        if (profile is not null)
            arguments.Add($"Pole:Profile={profile}");
        if (filePath is not null)
            arguments.Add($"Database:FilePath={filePath}");
        if (profile is null or "MongoDB")
        {
            arguments.Add("Parameters:mongo-username=graph-only");
            arguments.Add("Parameters:mongo-password=graph-only-not-a-credential");
        }

        return CreateConfiguredAsync(arguments);
    }

    public static Task<IDistributedApplicationTestingBuilder> CreateConfiguredAsync(IEnumerable<string> configuration)
    {
        var arguments = configuration.ToArray();
        return DistributedApplicationTestingBuilder.CreateAsync<Projects.Pole_AppHost>(
            arguments,
            (_, settings) =>
            {
                settings.DisableDefaults = true;
                settings.EnvironmentName = "Development";
                settings.Configuration = new ConfigurationManager();
                settings.Configuration.AddCommandLine(arguments);
            });
    }

    public static async Task<IReadOnlyDictionary<string, string>> EnvironmentAsync(
        IResource resource,
        DistributedApplicationOperation operation,
        IServiceProvider services)
    {
        var configuration = await ExecutionConfigurationBuilder.Create(resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(
                new DistributedApplicationExecutionContext(
                    new DistributedApplicationExecutionContextOptions(operation)
                    {
                        Services = services,
                    }));
        Assert.Null(configuration.Exception);
        return configuration.EnvironmentVariables.ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pole.slnx")))
                return directory.FullName;
        throw new InvalidOperationException("The test output must be under the Pole checkout.");
    }
}
