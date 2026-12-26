// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Xunit;

namespace Pole.Features.Audit.Tests.Integration;

/// <summary>A command commits only when its actor enters, its writes succeed and its actor completes.</summary>
[Collection(nameof(AuditMongoCollection))]
public sealed class ActorCommandTransactionTests(
    AuditMongoFixture fixture
) : IAsyncLifetime
{
    private static readonly ActorMutation Mutation = new("tenant-1", [], ChangedWithoutEntry: true);
    private readonly TestActor _actor = new();

    private IMongoCollection<BsonDocument> Documents =>
        fixture.Database.GetCollection<BsonDocument>("actor-command-transactions");

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task An_accepted_command_commits_and_its_actor_records_the_mutation()
    {
        Assert.Equal("written", await RunAsync(new CommandTransactions(fixture.Transactions)));

        Assert.Equal(["enter", "write", "complete"], _actor.Steps);
        Assert.Same(Mutation, _actor.Recorded);
        Assert.Equal(1, await CountAsync());
    }

    [Theory]
    [InlineData("enter", "declined", new[] { "enter" })]
    [InlineData("write", "refused", new[] { "enter", "write" })]
    [InlineData("complete", "declined", new[] { "enter", "write", "complete" })]
    public async Task A_refusal_at_any_step_leaves_nothing(
        string refusedStep,
        string expected,
        string[] steps)
    {
        _actor.DeclinedStep = refusedStep;

        Assert.Equal(expected, await RunAsync(new CommandTransactions(fixture.Transactions)));

        Assert.Equal(steps, _actor.Steps);
        Assert.Equal(0, await CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_joined_command_persists_only_when_the_owner_commits(bool commit)
    {
        await fixture.Transactions.InvokeOutcomeAsync<bool>(async (tx, _) =>
        {
            var joined = new CommandTransactions(fixture.Transactions);
            joined.Join(tx.AllowJoin());
            Assert.Equal("written", await RunAsync(joined));
            return commit ? tx.Commit(true) : tx.Abort(false);
        });

        Assert.Equal(commit ? 1 : 0, await CountAsync());
    }

    private Task<string> RunAsync(CommandTransactions transactions) =>
        new ActorCommandTransaction(transactions, _actor).RunAsync<string>(
            async (session, ct) =>
            {
                _actor.Steps.Add("write");
                await Documents.InsertOneAsync(session, new BsonDocument("name", "command"), null, ct);
                return _actor.DeclinedStep == "write"
                    ? new ActorCommandRefused<string>("refused")
                    : new ActorCommandWritten<string>("written", Mutation);
            },
            declined =>
            {
                Assert.IsType<TestDeclined>(declined);
                return "declined";
            },
            default);

    private Task<long> CountAsync() => Documents.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);

    private sealed record TestDeclined : ActorDeclined;

    private sealed class TestActor : IActorTransaction
    {
        public List<string> Steps { get; } = [];

        public string? DeclinedStep { get; set; }

        public ActorMutation? Recorded { get; private set; }

        public Task<EnterActorOutcome> EnterAsync(IClientSessionHandle session, CancellationToken cancellationToken)
        {
            Steps.Add("enter");
            return Task.FromResult<EnterActorOutcome>(
                DeclinedStep == "enter" ? new TestDeclined() : new ActorEntered());
        }

        public Task<CompleteActorOutcome> CompleteAsync(
            ActorMutation mutation,
            IClientSessionHandle session,
            CancellationToken cancellationToken)
        {
            Steps.Add("complete");
            Recorded = mutation;
            return Task.FromResult<CompleteActorOutcome>(
                DeclinedStep == "complete" ? new TestDeclined() : new ActorCompleted());
        }
    }
}
