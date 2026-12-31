// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Hangfire;
using Hangfire.Common;
using Hangfire.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Pole.Platform.Hosting;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Database;

[Collection(IntegrationTestCollection.HangfireLogging)]
public sealed class HangfireDatabaseTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string FallbackDatabase = "pole-database";

    [Fact]
    public async Task HangfireUsesTheDatabaseNamedInTheConnectionString()
    {
        var configured = Database.DatabaseNamespace.DatabaseName;

        Assert.Equal(configured, await StartHangfireAsync(configured));

        Assert.Contains("hangfire.schema", await CollectionsAsync(configured));
        Assert.Contains("hangfire.jobGraph", await CollectionsAsync(configured));
        Assert.Empty(await CollectionsAsync(FallbackDatabase));
    }

    [Fact]
    public async Task HangfireUsesTheFallbackDatabaseWhenTheConnectionStringNamesNone()
    {
        try
        {
            Assert.Equal(FallbackDatabase, await StartHangfireAsync(null));

            Assert.Contains("hangfire.schema", await CollectionsAsync(FallbackDatabase));
            Assert.Contains("hangfire.jobGraph", await CollectionsAsync(FallbackDatabase));
        }
        finally
        {
            await Database.Client.DropDatabaseAsync(FallbackDatabase);
        }
    }

    /// <summary>Composes the database and Hangfire like Pole.Server, and returns the name of the vPole database.</summary>
    private async Task<string> StartHangfireAsync(string? databaseName)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["ConnectionStrings:pole-database"] = new MongoUrlBuilder
        {
            Server = Database.Client.Settings.Server,
            DirectConnection = true,
            DatabaseName = databaseName,
        }.ToString();
        builder.AddMongoDBClient("pole-database");
        builder.Services.AddDatabase().AddHangfireWithMongo(builder.Configuration);
        await using var app = builder.Build();
        try
        {
            app.InitializeHangfireJobStorage();
            app.Services
                .GetRequiredService<IRecurringJobManager>()
                .AddOrUpdate("database-probe", Job.FromExpression(() => Probe()), Cron.Yearly());
            return app.Services.GetRequiredService<IMongoDatabase>().DatabaseNamespace.DatabaseName;
        }
        finally
        {
            // AddHangfire binds the process-wide log provider to this host, which is about to be disposed.
            LogProvider.SetCurrentLogProvider(null);
        }
    }

    private async Task<List<string>> CollectionsAsync(string databaseName) =>
        await (await Database.Client.GetDatabase(databaseName).ListCollectionNamesAsync()).ToListAsync();

    public static void Probe()
    {
    }
}
