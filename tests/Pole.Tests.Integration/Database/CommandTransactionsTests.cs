// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Database;

[Collection(IntegrationTestCollection.Global4)]
public sealed class CommandTransactionsTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private IMongoCollection<BsonDocument> Documents => Database.GetCollection<BsonDocument>("command-transactions");

    private MongoRunTransaction Owner => new(Database.Client);

    [Fact]
    public async Task ACommandOutsideAnotherTransactionCommitsOrAbortsItsOwn()
    {
        Assert.Equal("done", await new CommandTransactions(Owner).InvokeOutcomeAsync(Write("own", commit: true)));
        Assert.Equal(
            "refused",
            await new CommandTransactions(Owner).InvokeOutcomeAsync(Write("aborted", commit: false)));

        Assert.Equal(["own"], await NamesAsync());
    }

    [Fact]
    public async Task JoinedCommandsPersistOnlyWhenTheOwnerCommits()
    {
        await Owner.InvokeOutcomeAsync<bool>(async (tx, ct) =>
        {
            Assert.Equal("done", await Joined(tx).InvokeOutcomeAsync(Write("first", commit: true), ct));
            Assert.Equal("done", await Joined(tx).InvokeOutcomeAsync(Write("second", commit: true), ct));
            Assert.Equal(0L, await Documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, null, ct));
            return tx.Commit(true);
        });
        await Owner.InvokeOutcomeAsync<bool>(async (tx, ct) =>
        {
            Assert.Equal("done", await Joined(tx).InvokeOutcomeAsync(Write("discarded", commit: true), ct));
            return tx.Abort(false);
        });

        Assert.Equal(["first", "second"], await NamesAsync());
    }

    [Fact]
    public async Task AnAbortedJoinedCommandReturnsItsOutcomeAndTheOwnerCanAbort()
    {
        var outcome = await Owner.InvokeOutcomeAsync<string>(async (tx, ct) =>
            tx.Abort(await Joined(tx).InvokeOutcomeAsync(Write("refused", commit: false), ct)));

        Assert.Equal("refused", outcome);
        Assert.Empty(await NamesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOwnerCannotCommitAfterAJoinedCommandAbortedOrFailed(bool fails)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Owner.InvokeOutcomeAsync<bool>(async (tx, ct) =>
        {
            await Documents.InsertOneAsync(tx.Session, new BsonDocument("name", "owner"), null, ct);
            if (fails)
                await Assert.ThrowsAsync<TimeoutException>(() => Joined(tx)
                    .InvokeOutcomeAsync<string>(
                        async (joined, token) =>
                        {
                            await Documents.InsertOneAsync(
                                joined.Session,
                                new BsonDocument("name", "partial"),
                                null,
                                token);
                            throw new TimeoutException();
                        },
                        ct));
            else
                await Joined(tx).InvokeOutcomeAsync(Write("partial", commit: false), ct);
            return tx.Commit(true);
        }));

        Assert.Empty(await NamesAsync());
    }

    [Fact]
    public async Task ATransientFailureInAJoinedCommandRetriesTheWholeTransaction()
    {
        var attempts = 0;
        await Owner.InvokeOutcomeAsync<bool>(async (tx, ct) =>
        {
            attempts++;
            await Documents.InsertOneAsync(tx.Session, new BsonDocument("name", "owner"), null, ct);
            await Joined(tx)
                .InvokeOutcomeAsync<string>(
                    async (joined, token) =>
                    {
                        await Documents.InsertOneAsync(joined.Session, new BsonDocument("name", "joined"), null, token);
                        if (attempts > 1)
                            return joined.Commit("done");
                        var transient = new MongoException("Injected transient failure.");
                        transient.AddErrorLabel("TransientTransactionError");
                        throw transient;
                    },
                    ct);
            return tx.Commit(true);
        });

        Assert.Equal(2, attempts);
        Assert.Equal(["joined", "owner"], await NamesAsync());
    }

    [Fact]
    public async Task ACommandCannotJoinATransactionThatEnded()
    {
        CommandTransactions? late = null;
        await Owner.InvokeOutcomeAsync<bool>((tx, _) =>
        {
            late = Joined(tx);
            return Task.FromResult(tx.Commit(true));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            late!.InvokeOutcomeAsync(Write("late", commit: true)));
        Assert.Empty(await NamesAsync());
    }

    private CommandTransactions Joined<TOutcome>(MongoTransactionContext<TOutcome> owner)
        where TOutcome : notnull
    {
        var transactions = new CommandTransactions(Owner);
        transactions.Join(owner.AllowJoin());
        Assert.True(transactions.IsJoined);
        return transactions;
    }

    private Func<MongoTransactionContext<string>, CancellationToken, Task<MongoTransactionDecision<string>>> Write(
        string name,
        bool commit) => async (tx, ct) =>
    {
        await Documents.InsertOneAsync(tx.Session, new BsonDocument("name", name), null, ct);
        return commit ? tx.Commit("done") : tx.Abort("refused");
    };

    private async Task<string[]> NamesAsync() =>
        (await Documents.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync())
        .Select(document => document["name"].AsString)
        .Order(StringComparer.Ordinal)
        .ToArray();
}
