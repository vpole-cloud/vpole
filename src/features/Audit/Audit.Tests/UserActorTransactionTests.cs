// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class UserActorTransactionTests
{
    private static readonly ActorMutation Mutation = new(
        "tenant-1",
        [new ActorAuditEntry("pole/test.changed", [new AuditSubject("pole/test", "1", "first", "group-1")], [])]);

    [Fact]
    public async Task Entries_are_recorded_with_the_user_of_the_scope()
    {
        var actors = new ActorContext();
        actors.Establish(new UserActor("user-1", "user@example.test", false));
        var recorded = new List<AppendTenantAuditRecordRequest>();
        var transaction = Create(actors, recorded);

        Assert.IsType<ActorEntered>((await transaction.EnterAsync(null!, default)).Value);
        Assert.IsType<ActorCompleted>((await transaction.CompleteAsync(Mutation, null!, default)).Value);

        var record = Assert.Single(recorded);
        Assert.Equal(new AuditUserActor("user-1", "user@example.test"), record.Actor);
        Assert.Equal(("tenant-1", "pole/test.changed"), (record.TenantId, record.ActionId));
        Assert.Same(Mutation.Entries[0].Subjects, record.Subjects);
    }

    [Fact]
    public async Task A_scope_without_a_user_records_nothing()
    {
        foreach (var actors in new[] { new ActorContext(), For(new AnonymousActor()), For(new WorkerActor()) })
        {
            var recorded = new List<AppendTenantAuditRecordRequest>();
            var transaction = Create(actors, recorded);

            await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.EnterAsync(null!, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                transaction.CompleteAsync(Mutation, null!, default));
            Assert.Empty(recorded);
        }
    }

    private static ScopeActorTransaction Create(IActorContext actors, List<AppendTenantAuditRecordRequest> recorded) =>
        new(
            actors,
            [
                new UserActorTransactions((
                    requests, _,
                    _) =>
                {
                    recorded.AddRange(requests);
                    return Task.CompletedTask;
                }),
            ]);

    private static ActorContext For(Actor actor)
    {
        var actors = new ActorContext();
        actors.Establish(actor);
        return actors;
    }

    private sealed record WorkerActor : Actor;
}
