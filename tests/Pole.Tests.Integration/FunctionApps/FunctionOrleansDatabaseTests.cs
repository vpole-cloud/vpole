// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Orleans.Configuration;
using Orleans.Providers.MongoDB.Configuration;
using Orleans.Runtime;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using RepositoryPaths = Pole.Testing.RepositoryPaths;
using TestResourceScope = Pole.Testing.TestResourceScope;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global2)]
public sealed class FunctionOrleansDatabaseTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string FallbackDatabase = "pole-database";
    private const string FormerDatabase = "pole-orleans";

    private static readonly string[] OrleansCollections =
    [
        "Functions_OrleansMembershipV3",
        "Functions_OrleansMembershipV3_TableVersion",
        "Functions_function-revision-coordination",
    ];

    [Fact]
    public async Task Installations_with_different_databases_on_one_server_form_separate_clusters()
    {
        var configured = Database.DatabaseNamespace.DatabaseName;
        var resources = new TestResourceScope("Orleans databases");
        foreach (var name in new[] { FallbackDatabase, FormerDatabase })
            resources.Defer($"drop {name}", token => Fixture.Client.DropDatabaseAsync(name, token));
        await resources.RunAsync(async () =>
        {
            var first = await StartAsync(resources, configured, "first");
            var second = await StartAsync(resources, databaseName: null, "second");
            var key = new FunctionRevisionCoordinationKey("tenant", "app", "revision").ToGrainKey();

            await Coordinator(first, key).BeginActivationAsync(new FunctionActivationBeginRequest("first", 1, 0, 0));
            Assert.Equal(0, (await Coordinator(second, key).GetSnapshotAsync()).Generation);
            await Coordinator(second, key).BeginActivationAsync(new FunctionActivationBeginRequest("second", 1, 0, 0));

            Assert.Equal("first", Assert.Single(await MembersAsync(first)).Name);
            Assert.Equal("second", Assert.Single(await MembersAsync(second)).Name);
            Assert.Equal(OrleansCollections, await CollectionsAsync(configured));
            Assert.Equal(OrleansCollections, await CollectionsAsync(FallbackDatabase));
            Assert.Empty(await CollectionsAsync(FormerDatabase));
        });
    }

    [Theory]
    [InlineData(null, "vpole")]
    [InlineData(FormerDatabase, FormerDatabase)]
    public void Membership_and_grain_state_use_the_same_database(string? explicitName, string expected)
    {
        using var host = CreateHost("vpole", "options", explicitName);

        var membership = host.Services.GetRequiredService<IOptions<MongoDBMembershipTableOptions>>().Value;
        var state = host.Services
            .GetRequiredService<IOptionsMonitor<MongoDBGrainStorageOptions>>()
            .Get(FunctionCoordinationStorage.ProviderName);

        Assert.Equal(expected, membership.DatabaseName);
        Assert.Equal(expected, state.DatabaseName);
    }

    [Fact]
    public async Task An_empty_database_name_is_refused()
    {
        using var host = CreateHost("vpole", "empty", explicitName: "");

        var failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(nameof(FunctionOrleansOptions.DatabaseName), failure.Message);
    }

    private async Task<IHost> StartAsync(
        TestResourceScope resources,
        string? databaseName,
        string siloName)
    {
        var host = CreateHost(databaseName, siloName);
        var cleanup = resources.CreateCleanupSequence($"silo {siloName}");
        cleanup.Defer("stop silo", token => host.StopAsync(token));
        cleanup.Defer(
            "dispose silo",
            _ =>
            {
                host.Dispose();
                return Task.CompletedTask;
            });
        await host.StartAsync();
        return host;
    }

    /// <summary>Composes the database and Orleans like Pole.Server, with its real settings file.</summary>
    private IHost CreateHost(
        string? databaseName,
        string siloName,
        string? explicitName = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration.AddJsonFile(
            Path.Combine(RepositoryPaths.FindRoot(), "src", "api", "Pole.Server", "appsettings.json"));
        // Outside Kubernetes, and two hosts on one machine need two ports.
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:pole-database"] = new MongoUrlBuilder
                {
                    Server = Fixture.Client.Settings.Server,
                    DirectConnection = true,
                    DatabaseName = databaseName,
                }.ToString(),
                [$"{FunctionOrleansOptions.SectionName}:UseKubernetesHosting"] = "false",
                [$"{FunctionOrleansOptions.SectionName}:SiloPort"] = GetFreePort().ToString(),
            });
        if (explicitName is not null)
            builder.Configuration[$"{FunctionOrleansOptions.SectionName}:DatabaseName"] = explicitName;
        builder.AddMongoDBClient("pole-database");
        builder.AddFunctionOrleansHosting();
        builder.Services.AddDatabase();
        builder.Services.AddSingleton(new FunctionGatewayOptions());
        builder.Services.AddSingleton(new FunctionCoordinationOptions());
        builder.Services.Configure<SiloOptions>(options => options.SiloName = siloName);
        return builder.Build();
    }

    private static IFunctionRevisionCoordinatorGrain Coordinator(IHost host, string key) => host.Services
        .GetRequiredService<IGrainFactory>()
        .GetGrain<IFunctionRevisionCoordinatorGrain>(key);

    private static async Task<IEnumerable<ClusterMember>> MembersAsync(IHost host)
    {
        var membership = host.Services.GetRequiredService<IClusterMembershipService>();
        await membership.Refresh();
        return membership.CurrentSnapshot.Members.Values;
    }

    private async Task<string[]> CollectionsAsync(string databaseName) =>
        (await (await Fixture.Client.GetDatabase(databaseName).ListCollectionNamesAsync()).ToListAsync())
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
