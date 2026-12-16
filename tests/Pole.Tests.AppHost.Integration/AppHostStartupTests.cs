using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.JavaScript;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Testing;
using Pole.Database;
using Pole.Migrations;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;
using Skrynia;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.AppHost.Integration;

public sealed class AppHostStartupTests(
    ITestOutputHelper output
)
{
    [Theory]
    [InlineData("MongoDB")]
    [InlineData("Embedded")]
    public async Task Real_AppHost_starts_its_selected_database_profile(string profile)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var embedded = profile == "Embedded";
        var runId = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(AppHostTestGraph.RepositoryRoot, "bin", "apphost-profile-tests", runId);
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        output.WriteLine($"{profile} AppHost evidence: {directory}");
        var databasePath = Path.Combine(directory, "pole.sqlite");
        var keyPath = Path.Combine(directory, "key.b64");
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await File.WriteAllTextAsync(keyPath, key, budget.Token);
        var reservations = new List<TcpListener>();
        try
        {
            await using var kubernetes = await BootstrapKubernetesFixture.StartAsync(directory, budget.Token);
            var keycloakPassword = "Kc-" + Guid.NewGuid().ToString("N");
            var rabbitPassword = "Rabbit-" + Guid.NewGuid().ToString("N");
            var arguments = new List<string>
            {
                $"Pole:Profile={profile}",
                "E2E:Enabled=true",
                "Realtime:Enabled=false",
                "LocalSourceBuilds:Enabled=false",
                "Parameters:keycloak-username=profile-test",
                $"Parameters:keycloak-password={keycloakPassword}",
                "Parameters:rabbitmq-username=profile-test",
                $"Parameters:rabbitmq-password={rabbitPassword}",
                "Parameters:envelope-encryption-active-key-id=profile-test",
                "Parameters:envelope-encryption-active-key-version=1",
                $"Parameters:envelope-encryption-active-key-path={keyPath}",
            };
            if (embedded)
                arguments.Add($"Database:FilePath={databasePath}");
            else
            {
                arguments.Add("Parameters:mongo-username=profile-test");
                arguments.Add($"Parameters:mongo-password={rabbitPassword}");
            }

            await using var builder = await AppHostTestGraph.CreateConfiguredAsync(arguments);
            if (embedded)
                Assert.DoesNotContain(
                    builder.Resources,
                    resource => resource.Name.Contains("mongo", StringComparison.OrdinalIgnoreCase) ||
                        resource.Name == "pole-database");
            else
                Assert.Contains(builder.Resources, resource => resource.Name == "pole-database");
            var containers = builder.Resources.OfType<ContainerResource>().ToArray();
            Assert.Equal(embedded ? 2 : 4, containers.Length);
            foreach (var container in containers)
            {
                Assert.Equal(
                    ContainerLifetime.Session,
                    container.Annotations.OfType<ContainerLifetimeAnnotation>().LastOrDefault()?.Lifetime ??
                    ContainerLifetime.Session);
                builder.CreateResourceBuilder(container)
                    .WithContainerRuntimeArgs("--label", $"pole.profile-test={runId}");
            }

            builder.CreateResourceBuilder<ContainerResource>("pole-rabbitmq")
                .WithEnvironment("RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS", "+S 2:2");
            builder.CreateResourceBuilder<ContainerResource>("pole-keycloak")
                .WithEnvironment("JAVA_OPTS_APPEND", "-XX:ActiveProcessorCount=2")
                .WithEnvironment("JAVA_OPTS_KC_HEAP", "-Xms64m -Xmx512m");
            // Browser execution is outside this startup boundary; keep the real frontend resource explicit-start.
            builder.CreateResourceBuilder<ViteAppResource>("frontend").WithExplicitStart();
            var api = builder.CreateResourceBuilder<ProjectResource>("pole-server");
            // Exercise the local graph's readiness dependency using isolated E2E lifetimes and ports.
            api.WaitFor(builder.CreateResourceBuilder<KeycloakResource>("pole-keycloak"));
            reservations.AddRange(Enumerable.Range(0, 4).Select(_ => ReservePort()));
            var ports = reservations.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            api.WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
                .WithEnvironment(
                    "ASPNETCORE_URLS",
                    string.Join(';', ports.Take(3).Select(port => $"http://127.0.0.1:{port}")))
                .WithEnvironment("Functions__Gateway__ControlPort", ports[0].ToString())
                .WithEnvironment("Functions__Gateway__PublicPort", ports[1].ToString())
                .WithEnvironment("Functions__Gateway__InternalPort", ports[2].ToString())
                .WithEnvironment("Functions__Orleans__SiloPort", ports[3].ToString())
                .WithEnvironment("Functions__Orleans__GatewayPort", "0")
                .WithEnvironment("Functions__Orleans__ClusterId", $"profile-{runId}")
                .WithEnvironment("DeploymentTargets__Bootstrap__Mode", "Kubeconfig")
                .WithEnvironment("DeploymentTargets__Bootstrap__KubeconfigPath", kubernetes.KubeconfigPath)
                .WithEndpoint("http", endpoint => endpoint.TargetPort = ports[0])
                .WithEndpoint("functions-public", endpoint => endpoint.TargetPort = ports[1])
                .WithEndpoint("functions-internal", endpoint => endpoint.TargetPort = ports[2]);
            var application = await builder.BuildAsync(budget.Token);
            var resources = new TestResourceScope($"{profile} AppHost profile", TimeSpan.FromSeconds(30));
            resources.Defer("dispose owned AppHost", _ => application.DisposeAsync().AsTask());
            resources.Defer("stop owned AppHost", token => application.StopAsync(token));
            await resources.RunAsync(async () =>
            {
                try
                {
                    foreach (var reservation in reservations)
                        reservation.Stop();
                    await application.StartAsync(budget.Token);
                    foreach (var name in new[] { "pole-keycloak", "pole-rabbitmq", "pole-server" })
                        await application.ResourceNotifications.WaitForResourceHealthyAsync(name, budget.Token);
                    Assert.Equal(
                        "http",
                        builder.CreateResourceBuilder<KeycloakResource>("pole-keycloak")
                            .GetEndpoint("management")
                            .Scheme);
                    var environment = await AppHostTestGraph.EnvironmentAsync(
                        api.Resource,
                        DistributedApplicationOperation.Run,
                        application.Services);
                    Assert.Equal(profile, environment["Pole__Profile"]);
                    if (embedded)
                    {
                        Assert.Equal(databasePath, environment["Database__FilePath"]);
                        Assert.DoesNotContain("ConnectionStrings__pole-database", environment.Keys);
                        Assert.DoesNotContain("ConnectionStrings__pole-mongo", environment.Keys);
                    }
                    else
                    {
                        Assert.Contains("ConnectionStrings__pole-database", environment.Keys);
                        Assert.Contains("ConnectionStrings__pole-mongo", environment.Keys);
                        Assert.DoesNotContain("Database__FilePath", environment.Keys);
                    }

                    using var client = application.CreateHttpClient("pole-server", "http");
                    using var ready = await client.GetAsync("/health", budget.Token);
                    Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
                    Assert.Equal(embedded, File.Exists(databasePath));
                    await File.WriteAllTextAsync(
                        Path.Combine(directory, "startup.json"),
                        JsonSerializer.Serialize(
                            new
                            {
                                profile = environment["Pole__Profile"],
                                keycloakPrimaryScheme = builder.CreateResourceBuilder<KeycloakResource>("pole-keycloak")
                                    .GetEndpoint("http")
                                    .Scheme,
                                keycloakManagementScheme
                                    = builder.CreateResourceBuilder<KeycloakResource>("pole-keycloak")
                                        .GetEndpoint("management")
                                        .Scheme,
                                filePath = environment.GetValueOrDefault("Database__FilePath"),
                                resources = builder.Resources.Select(resource =>
                                    new { resource.Name, type = resource.GetType().Name }),
                                mongoConnectionAbsent = !environment.ContainsKey("ConnectionStrings__pole-database"),
                                httpStatus = (int)ready.StatusCode,
                            },
                            new JsonSerializerOptions { WriteIndented = true }),
                        budget.Token);
                }
                finally
                {
                    using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var logger = application.Services.GetRequiredService<ResourceLoggerService>();
                    IResource[] diagnosticResources = [api.Resource, .. containers];
                    foreach (var resource in diagnosticResources)
                    {
                        var lines = new List<string>();
                        await foreach (var batch in logger.GetAllAsync(resource).WithCancellation(capture.Token))
                        foreach (var line in batch)
                            lines.Add(
                                line.Content
                                    .Replace(keycloakPassword, "[redacted]", StringComparison.Ordinal)
                                    .Replace(rabbitPassword, "[redacted]", StringComparison.Ordinal)
                                    .Replace(key, "[redacted]", StringComparison.Ordinal));
                        await File.WriteAllLinesAsync(
                            Path.Combine(directory, resource.Name + ".log"),
                            lines,
                            capture.Token);
                    }
                }
            });
            if (!embedded)
                return;
            var reopenWatch = Stopwatch.StartNew();
            using var owner = await ReopenAfterShutdownAsync(databasePath, budget.Token);
            var reopenMilliseconds = reopenWatch.ElapsedMilliseconds;
            var database = owner.Client.GetDatabase("pole-database");
            var ledger = await database.GetCollection<BsonDocument>("__migrations")
                .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(budget.Token);
            using var catalog = new ServiceCollection()
                .AddMigrations(PolePlatform.MigrationAssemblies).AddServiceMigrations().BuildServiceProvider();
            var expectedIds = catalog.GetServices<IMigration>()
                .Select(migration => migration is FeatureScopedMigration scoped
                    ? (BsonValue)new BsonString(scoped.DurableId) : new BsonObjectId(migration.Id)).ToArray();
            Assert.NotEmpty(expectedIds);
            Assert.Equal(expectedIds.Length, expectedIds.Distinct().Count());
            Assert.Equal(expectedIds.Length, ledger.Count);
            Assert.True(expectedIds.ToHashSet().SetEquals(ledger.Select(row => row["_id"])));
            Assert.All(ledger, row => Assert.Equal(BsonType.DateTime, row["AppliedOnUtc"].BsonType));
            var migrations = ledger.Count;
            Assert.Equal(
                1,
                await database.GetCollection<BsonDocument>("DeploymentTargets")
                    .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: budget.Token));
            Assert.Equal(
                1,
                await database.GetCollection<BsonDocument>("ComputeProfiles")
                    .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: budget.Token));
            await File.WriteAllTextAsync(
                Path.Combine(directory, "reopened.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        migrations,
                        fileOwnershipReleased = true,
                        reopenMilliseconds,
                        clientType = owner.Client.GetType().FullName,
                    }),
                budget.Token);
        }
        finally
        {
            foreach (var reservation in reservations)
                reservation.Stop();
            File.Delete(keyPath);
        }
    }

    private static async Task<SkryniaClient> ReopenAfterShutdownAsync(string path, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return SkryniaClient.Open(path);
            }
            catch (SkryniaDatabaseLockedException) when (elapsed.Elapsed < TimeSpan.FromSeconds(30))
            {
                // DCP can finish its stop notification before the dotnet-run child releases its lease.
                await Task.Delay(100, token);
            }
        }
    }

    private static TcpListener ReservePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }
}
