// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Xunit;

namespace Pole.Features.GitOps.Tests;

public sealed class GitOpsBsonSerializationTests
{
    private static readonly DateTime Now = new(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Current_persistence_attributes_round_trip_without_feature_registration()
    {
        RoundTrip(
            new ManagedDeclaration(
                "tenant/Widget/demo",
                "tenant",
                "Widget",
                "demo",
                "source",
                "https://example.test/source",
                "resource",
                "desired",
                "applied",
                null,
                false,
                "run",
                "Prepare",
                0,
                GitResourceMaterialization.Created,
                GitManagedProjectionsFactory.Create(
                    new GitManagedConfiguration("desired", "{}"),
                    new GitManagedConfiguration("applied", "{}"))));
        RoundTrip(
            new GitOperationReceipt(
                "receipt",
                "tenant",
                "source",
                "run",
                1,
                "Widget",
                "demo",
                "Prepare",
                "resource",
                "desired",
                null,
                false,
                1,
                null,
                3));
        RoundTrip(
            new GitAcceptedReference(
                "reference",
                new GitSourceIdentity("tenant", "source"),
                "consumer",
                new GitResourceIdentity("Widget", "demo", "resource"),
                true));
        RoundTrip(
            new GitSourceRequestReceipt(
                "request",
                "tenant",
                "source",
                "key",
                "hash",
                1,
                new GitRunInitiator(GitRunTrigger.Manual, "actor"),
                Now));
    }

    public static IEnumerable<object[]> StateCases() =>
    [
        [new GitRunWaiting(0)],
        [new GitRunClaimed(new GitRunLease("worker", 1, Now.AddMinutes(2)))],
        [new GitRunDelayed(2, Now.AddMinutes(1))],
        [new GitRunFinished(GitRunCompletion.Failed, Now)],
        [new GitRunFinished(GitRunCompletion.Blocked, Now)],
        [new GitRunFinished(GitRunCompletion.ConfigurationApplied, Now)],
        [new GitRunFinished(GitRunCompletion.AlreadyCurrent, Now)],
        [new GitRunFinished(GitRunCompletion.Superseded, Now)],
    ];

    [Theory]
    [MemberData(nameof(StateCases))]
    public void Every_current_run_state_uses_standard_BSON_discriminators(GitRunState state)
    {
        var run = GitReconciliationRunFactory.Create(
                new GitRunStamp(new GitSourceIdentity("tenant", "source"), "run", 1, 1, 1),
                new GitRepositoryLocation("Example", "connection", "repository", "main", ""),
                new GitRunInitiator(GitRunTrigger.Poll, null),
                Now,
                new GitInputUnresolved(),
                null) with
            {
                State = state,
            };
        var document = run.ToBsonDocument();
        Assert.Equal(BsonType.Document, document["State"].BsonType);
        Assert.Equal(state.GetType().Name, document["State"]["_t"].AsBsonArray.Last().AsString);
        Assert.Equal(state, BsonSerializer.Deserialize<GitReconciliationRun>(document).State);
        RoundTrip(run);
    }

    [Fact]
    public void A_blocked_run_keeps_its_blockers_and_a_run_stored_before_them_stays_readable()
    {
        var resource = new GitResourceIdentity("RedisService", "cache", "redis");
        var run = GitReconciliationRunFactory.Create(
                new GitRunStamp(new GitSourceIdentity("tenant", "source"), "run", 1, 1, 1),
                new GitRepositoryLocation("Example", "connection", "repository", "main", ""),
                new GitRunInitiator(GitRunTrigger.Poll, null),
                Now,
                new GitInputUnresolved(),
                null) with
            {
                Diagnostics =
                [
                    new GitRunDiagnostic(
                        "GitLifecycleDependencyRetained",
                        null,
                        null,
                        null,
                        new GitRunBlock(
                            resource,
                            null,
                            [
                                new GitRunBlocker(
                                    new GitResourceIdentity("ResourceConnection", "api-cache", "connection"),
                                    resource,
                                    GitLifecycleBlockerManager.Manual,
                                    null,
                                    GitLifecyclePresence.Active,
                                    new GitRunBlockerPage("pole/web-service", "service")),
                            ],
                            1)),
                ],
            };
        RoundTrip(run);

        var document = run.ToBsonDocument();
        document["Diagnostics"].AsBsonArray.Single().AsBsonDocument.Remove("Block");
        var old = BsonSerializer.Deserialize<GitReconciliationRun>(document);
        Assert.Equal(
            new GitRunDiagnostic("GitLifecycleDependencyRetained", null, null, null, null),
            Assert.Single(old.Diagnostics));
    }

    private static void RoundTrip<T>(T model)
        where T : notnull
    {
        var document = model.ToBsonDocument();
        Assert.True(document.Contains("_id"));
        Assert.False(document.Contains("Id"));
        Assert.Equal(BsonType.String, document["_id"].BsonType);
        Assert.Equal(document, BsonSerializer.Deserialize<T>(document).ToBsonDocument());
    }
}
