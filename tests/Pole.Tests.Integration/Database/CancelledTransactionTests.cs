// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Database;

[Collection(IntegrationTestCollection.Global4)]
public sealed class CancelledTransactionTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string CollectionName = "cancelled-transactions";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly FilterDefinition<BsonDocument> Document = new BsonDocument("_id", 1);

    private static readonly UpdateDefinition<BsonDocument> Change = new BsonDocument(
        "$set",
        new BsonDocument("changed", true));

    [Fact]
    public async Task Cancellation_before_the_commit_aborts_the_transaction()
    {
        await InsertAsync();
        using var caller = new CancellationTokenSource();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MongoRunTransaction(Fixture.Client).InvokeOutcomeAsync<string>(
                async (transaction, cancellationToken) =>
                {
                    await Documents(Fixture.Client)
                        .UpdateOneAsync(transaction.Session, Document, Change, cancellationToken: cancellationToken);
                    await caller.CancelAsync();
                    return transaction.Commit("committed");
                },
                caller.Token));

        Assert.Equal(caller.Token, exception.CancellationToken);
        await MongoCommandTrigger.AssertNoOpenTransactionAsync(Fixture.Client);
        Assert.False(await IsChangedAsync());
    }

    [Fact]
    public async Task Cancellation_between_two_attempts_starts_no_other_attempt()
    {
        await InsertAsync();
        using var caller = new CancellationTokenSource();
        using var client = MongoCommandTrigger.CreateClient(
            fixture.ConnectionString,
            started: command =>
            {
                if (command == "abortTransaction")
                    caller.Cancel();
            });
        var attempts = 0;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MongoRunTransaction(client).InvokeOutcomeAsync<string>(
                async (transaction, cancellationToken) =>
                {
                    attempts++;
                    await Documents(client).Find(transaction.Session, Document).SingleAsync(cancellationToken);
                    // Another writer is faster, so the write of the transaction conflicts and the driver tries again.
                    await Documents(Fixture.Client)
                        .UpdateOneAsync(
                            Document,
                            new BsonDocument("$inc", new BsonDocument("other", 1)),
                            cancellationToken: CancellationToken.None);
                    await Documents(client)
                        .UpdateOneAsync(transaction.Session, Document, Change, cancellationToken: cancellationToken);
                    return transaction.Commit("committed");
                },
                caller.Token));

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, attempts);
        await MongoCommandTrigger.AssertNoOpenTransactionAsync(Fixture.Client);
        Assert.False(await IsChangedAsync());
    }

    [Fact]
    public async Task Cancellation_after_the_commit_was_sent_still_returns_the_outcome()
    {
        await InsertAsync();
        using var caller = new CancellationTokenSource();
        using var client = MongoCommandTrigger.CreateClient(
            fixture.ConnectionString,
            started: command =>
            {
                if (command == "commitTransaction")
                    caller.Cancel();
            });

        var outcome = await ChangeAsync(new MongoRunTransaction(client), client, caller.Token);

        Assert.Equal("committed", outcome);
        Assert.True(caller.IsCancellationRequested);
        await MongoCommandTrigger.AssertNoOpenTransactionAsync(Fixture.Client);
        Assert.True(await IsChangedAsync());
    }

    [Fact]
    public async Task Unanswered_commit_of_a_cancelled_caller_ends_with_an_exception()
    {
        await InsertAsync();
        await using var relay = new AnswerRelay(new MongoUrl(fixture.ConnectionString).Server.Port);
        using var caller = new CancellationTokenSource();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = MongoCommandTrigger.CreateClient(
            $"mongodb://127.0.0.1:{relay.Port}/?directConnection=true",
            started: command =>
            {
                if (command != "commitTransaction")
                    return;
                caller.Cancel();
                cancelled.TrySetResult();
            });
        var clock = new NativeWatchTestClock();

        var change = ChangeAsync(new MongoRunTransaction(client, clock), client, caller.Token);
        await cancelled.Task.WaitAsync(Patience);
        clock.Advance(TimeSpan.FromSeconds(9));
        await relay.CommitAnswerHeld.WaitAsync(Patience);
        Assert.False(change.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change.WaitAsync(Patience));
        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Contains("unknown whether its writes were stored", exception.Message);
        // The server had committed. The caller cannot know this, so it must not get a result.
        Assert.True(await IsChangedAsync());
    }

    private Task<string> ChangeAsync(
        MongoRunTransaction transactions,
        IMongoClient client,
        CancellationToken cancellationToken) => transactions.InvokeOutcomeAsync<string>(
        async (transaction, token) =>
        {
            await Documents(client).UpdateOneAsync(transaction.Session, Document, Change, cancellationToken: token);
            return transaction.Commit("committed");
        },
        cancellationToken);

    private IMongoCollection<BsonDocument> Documents(IMongoClient client) => client
        .GetDatabase(Database.DatabaseNamespace.DatabaseName)
        .GetCollection<BsonDocument>(CollectionName);

    private Task InsertAsync() => Documents(Fixture.Client).InsertOneAsync(new BsonDocument("_id", 1));

    private async Task<bool> IsChangedAsync() =>
        (await Documents(Fixture.Client).Find(Document).SingleAsync()).Contains("changed");

    /// <summary>Passes everything to MongoDB, but keeps the answer to a commit, like a server that no longer responds.</summary>
    private sealed class AnswerRelay : IAsyncDisposable
    {
        private readonly TaskCompletionSource
            commitAnswerHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stopping = new();
        private readonly int target;
        private readonly Task accepting;

        public AnswerRelay(int target)
        {
            this.target = target;
            listener.Start();
            accepting = AcceptAsync();
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public Task CommitAnswerHeld => commitAnswerHeld.Task;

        public async ValueTask DisposeAsync()
        {
            await stopping.CancelAsync();
            await accepting;
            listener.Dispose();
            stopping.Dispose();
        }

        private async Task AcceptAsync()
        {
            var connections = new List<Task>();
            try
            {
                while (true)
                    connections.Add(RelayAsync(await listener.AcceptTcpClientAsync(stopping.Token)));
            }
            catch (OperationCanceledException)
            {
                await Task.WhenAll(connections);
            }
        }

        private async Task RelayAsync(TcpClient accepted)
        {
            using var client = accepted;
            using var server = new TcpClient();
            try
            {
                await server.ConnectAsync(IPAddress.Loopback, target, stopping.Token);
                // The driver checks the server over other connections, so only the one with the commit goes silent.
                var commitSent = new StrongBox<bool>();
                await Task.WhenAny(
                    PassRequestsAsync(client.GetStream(), server.GetStream(), commitSent),
                    ReturnAnswersAsync(server.GetStream(), client.GetStream(), commitSent));
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException)
            {
                // The test or the driver closed the connection.
            }
        }

        private async Task PassRequestsAsync(
            NetworkStream client,
            NetworkStream server,
            StrongBox<bool> commitSent)
        {
            var buffer = new byte[16 * 1024];
            int count;
            while ((count = await client.ReadAsync(buffer, stopping.Token)) > 0)
            {
                if (buffer.AsSpan(0, count).IndexOf("commitTransaction"u8) >= 0)
                    Volatile.Write(ref commitSent.Value, true);
                await server.WriteAsync(buffer.AsMemory(0, count), stopping.Token);
            }
        }

        private async Task ReturnAnswersAsync(
            NetworkStream server,
            NetworkStream client,
            StrongBox<bool> commitSent)
        {
            var buffer = new byte[16 * 1024];
            int count;
            while ((count = await server.ReadAsync(buffer, stopping.Token)) > 0)
            {
                if (Volatile.Read(ref commitSent.Value))
                {
                    commitAnswerHeld.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, stopping.Token);
                }

                await client.WriteAsync(buffer.AsMemory(0, count), stopping.Token);
            }
        }
    }
}
