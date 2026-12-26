// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>Cancels an operation at an exact command of MongoDB and shows what stays open on the server.</summary>
public static class MongoCommandTrigger
{
    /// <summary>A client with its own sessions. The actions get the name of each command and run before it goes on.</summary>
    public static MongoClient CreateClient(
        string connectionString,
        Action<string>? started = null,
        Action<string>? succeeded = null)
    {
        var settings = MongoClientSettings.FromConnectionString(connectionString);
        settings.ClusterConfigurator = cluster =>
        {
            cluster.Subscribe<CommandStartedEvent>(command => started?.Invoke(command.CommandName));
            cluster.Subscribe<CommandSucceededEvent>(command => succeeded?.Invoke(command.CommandName));
        };
        return new MongoClient(settings);
    }

    public static async Task AssertNoOpenTransactionAsync(IMongoClient client)
    {
        var admin = client.GetDatabase("admin");
        try
        {
            var status = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("serverStatus", 1));
            Assert.Equal(0, status["transactions"]["currentOpen"].ToInt64());
        }
        finally
        {
            // Otherwise the drop of the test database waits for the open transaction.
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument("killAllSessions", new BsonArray()));
        }
    }
}
