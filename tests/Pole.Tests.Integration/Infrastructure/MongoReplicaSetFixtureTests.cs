// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The fixtures belong to the cases here, because a case has to see how its fixture ends.</summary>
public sealed class MongoReplicaSetFixtureTests
{
    [Fact]
    public async Task OpenTransactionFailsTheUserOfTheServerAndReplacesIt()
    {
        var fixture = new MongoReplicaSetFixture();
        await fixture.InitializeAsync();
        var connection = fixture.ConnectionString;
        // The session outlives its server here, and its end would wait for that server as long as the client allows.
        var settings = MongoClientSettings.FromConnectionString(connection);
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(2);
        using var client = new MongoClient(settings);
        // The transaction uses no database of the fixture, because the drop of such a database would wait for it.
        var documents = client.GetDatabase("open-transaction").GetCollection<BsonDocument>("documents");
        await documents.InsertOneAsync([]);
        using var session = await client.StartSessionAsync();
        session.StartTransaction();
        await documents.InsertOneAsync(session, []);

        var failure = await Assert.ThrowsAsync<MongoServerNotCleanException>(fixture.DisposeAsync);

        Assert.Contains("1 open transactions", failure.Message, StringComparison.Ordinal);
        await AssertNextServerIsNot(connection);
    }

    [Fact]
    public async Task DatabaseThatWasNotDroppedFailsTheUserOfTheServerAndReplacesIt()
    {
        var fixture = new MongoReplicaSetFixture();
        await fixture.InitializeAsync();
        var connection = fixture.ConnectionString;
        _ = fixture.CreateDatabase();

        var failure = await Assert.ThrowsAsync<MongoServerNotCleanException>(fixture.DisposeAsync);

        Assert.Contains("left 1 databases", failure.Message, StringComparison.Ordinal);
        await AssertNextServerIsNot(connection);
    }

    private static async Task AssertNextServerIsNot(string connection)
    {
        var next = new MongoReplicaSetFixture();
        await next.InitializeAsync();
        Assert.NotEqual(connection, next.ConnectionString);
        await next.DisposeAsync();
    }
}
