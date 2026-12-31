// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The tests left something on their server. The export of the test evidence knows this type by its name.</summary>
public sealed class MongoServerNotCleanException(
    string message
) : Exception(message);

/// <summary>
/// The MongoDB server of a test class or of a tenant collection. The servers come from a pool, because a container for
/// each class would cost minutes. Some tests look at the whole server, so it has only one user at a time.
/// </summary>
public sealed class MongoReplicaSetFixture : IAsyncLifetime
{
    private static readonly TimeSpan OpenTransactionTimeout = TimeSpan.FromSeconds(5);

    private static readonly ServerPool<Testing.MongoReplicaSetFixture> Servers = new(
        StartServerAsync,
        server => server.DisposeAsync());

    private readonly List<TestDatabaseScope> _databases = [];
    private readonly Lock _lock = new();
    private Testing.MongoReplicaSetFixture? _server;

    public TestDatabaseScope SharedDatabase { get; private set; } = null!;
    public MongoTestStore DbContext => SharedDatabase.DbContext;
    public string ConnectionString => Server.ConnectionString;
    public IMongoClient Client => Server.Client;
    public IMongoDatabase Database => Server.Database;

    private Testing.MongoReplicaSetFixture Server =>
        _server ?? throw new InvalidOperationException("The fixture has no MongoDB server.");

    public async Task InitializeAsync()
    {
        _server = await Servers.RentAsync();
        SharedDatabase = Track(new TestDatabaseScope(Database));
    }

    /// <summary>A server that is not clean fails its last user and never reaches the next one.</summary>
    public async Task DisposeAsync()
    {
        if (_server is not { } server)
            return;
        _server = null;
        try
        {
            await SharedDatabase.DisposeAsync();
            await AssertCleanAsync(server.Client);
        }
        catch (Exception failure)
        {
            await StopFailedServerAsync(() => Servers.DiscardAsync(server), failure);
            throw;
        }

        Servers.Return(server);
    }

    public TestDatabaseScope CreateDatabase(IntegrationSchemaProfile schemaProfile = IntegrationSchemaProfile.Full) =>
        Track(
            new TestDatabaseScope(
                Client.GetDatabase("pole-integration-" + Guid.NewGuid().ToString("N")),
                schemaProfile));

    /// <summary>The test framework calls this once, after the last collection.</summary>
    public static Task StopServersAsync() => Servers.StopAllAsync();

    private static async Task<Testing.MongoReplicaSetFixture> StartServerAsync()
    {
        var server = new Testing.MongoReplicaSetFixture();
        try
        {
            await server.InitializeAsync();
            return server;
        }
        catch (Exception failure)
        {
            await StopFailedServerAsync(server.DisposeAsync, failure);
            throw;
        }
    }

    /// <summary>A failed stop must not hide why the server has to stop.</summary>
    private static async Task StopFailedServerAsync(Func<Task> stop, Exception failure)
    {
        try
        {
            await stop();
        }
        catch (Exception stopFailure)
        {
            throw new AggregateException(failure, stopFailure);
        }
    }

    private TestDatabaseScope Track(TestDatabaseScope database)
    {
        lock (_lock)
        {
            _databases.Add(database);
        }

        return database;
    }

    private async Task AssertCleanAsync(IMongoClient client)
    {
        lock (_lock)
        {
            var left = _databases.Count(database => !database.IsDropped);
            if (left > 0)
                throw new MongoServerNotCleanException(
                    $"The tests left {left} databases on their MongoDB server, so the server was replaced.");
        }

        var admin = client.GetDatabase("admin");
        using var answer = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // A cancelled operation may still end its transaction for a moment.
        var timeoutAt = DateTime.UtcNow + OpenTransactionTimeout;
        while (true)
        {
            var status = await admin.RunCommandAsync<BsonDocument>(
                new BsonDocument("serverStatus", 1),
                cancellationToken: answer.Token);
            var open = status["transactions"]["currentOpen"].ToInt64();
            if (open == 0)
                return;
            if (DateTime.UtcNow >= timeoutAt)
                throw new MongoServerNotCleanException(
                    $"The tests left {open} open transactions on their MongoDB server, so the server was replaced.");
            await Task.Delay(100);
        }
    }
}
