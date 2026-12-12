// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Audit.Migrations;
using Pole.Observability;
using Xunit;

namespace Pole.Features.Audit.Tests.Integration;

[Collection(nameof(AuditMongoCollection))]
public sealed class AppendPlatformAuditRecordTests(
    AuditMongoFixture fixture
) : IAsyncLifetime
{
    private const string TargetId = "507f1f77bcf86cd799439014";

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Record_commits_with_the_change_and_keeps_trace_and_expiry()
    {
        await using var services = fixture.CreateServices(retentionDays: 30);
        var append = services.GetRequiredService<AppendPlatformAuditRecord>();
        var changes = Changes();

        using (TraceContext.Push(TraceContext.Create("0af7651916cd43dd8448eb211c80319c", "corr-platform")))
        {
            await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await changes.InsertOneAsync(
                    transaction.Session,
                    new BsonDocument("_id", TargetId),
                    cancellationToken: ct);
                await append(Request(), transaction.Session, ct);
                return transaction.Commit("committed");
            });
        }

        var record = Assert.Single(
            await fixture.PlatformRecords.Find(FilterDefinition<PlatformAuditRecord>.Empty).ToListAsync());
        Assert.Equal(AuditMongoFixture.PlatformActionId, record.ActionId);
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", record.TraceId);
        Assert.Equal("corr-platform", record.CorrelationId);
        Assert.Equal(record.OccurredAtUtc.AddDays(30), record.ExpiresAtUtc);
        Assert.Equal(new UserAuditActorRecord("admin-1", "admin@example.test"), record.Actor);
        Assert.Equal(
            [new AuditChangeRecord("displayName", new AuditChangeValuesRecord("old", "new"))],
            record.Changes);
        Assert.Equal(0, await fixture.Records.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Fact]
    public async Task Aborted_or_failed_change_leaves_no_record()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendPlatformAuditRecord>();

        await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
        {
            await append(Request(), transaction.Session, ct);
            return transaction.Abort("conflict");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await append(Request(), transaction.Session, ct);
                throw new InvalidOperationException("Change failed after its record.");
            }));

        Assert.Equal(0, await fixture.PlatformRecords.CountDocumentsAsync(FilterDefinition<PlatformAuditRecord>.Empty));
    }

    [Fact]
    public async Task Append_outside_a_transaction_or_with_an_unregistered_action_is_rejected()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendPlatformAuditRecord>();
        using var session = await fixture.Client.StartSessionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => append(Request(), session));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                // A tenant action is not a platform action.
                await append(Request() with { ActionId = AuditMongoFixture.ActionId }, transaction.Session, ct);
                return transaction.Commit("committed");
            }));

        Assert.Equal(0, await fixture.PlatformRecords.CountDocumentsAsync(FilterDefinition<PlatformAuditRecord>.Empty));
    }

    [Fact]
    public async Task Migration_creates_history_and_expiry_indexes()
    {
        var indexes = await (await fixture.PlatformRecords.Indexes.ListAsync()).ToListAsync();
        var byName = indexes.ToDictionary(index => index["name"].AsString);

        Assert.Equal(0, byName[PlatformAuditRecordIndexesMigration.ExpiryIndexName]["expireAfterSeconds"].ToInt32());
        Assert.Equal(
            new BsonDocument { ["OccurredAtUtc"] = -1, ["_id"] = -1 },
            byName[PlatformAuditRecordIndexesMigration.HistoryIndexName]["key"].AsBsonDocument);
    }

    private IMongoCollection<BsonDocument> Changes() => fixture.Database.GetCollection<BsonDocument>("Changes");

    private static AppendPlatformAuditRecordRequest Request() => new(
        AuditMongoFixture.PlatformActionId,
        new AuditUserActor("admin-1", "admin@example.test"),
        [new AuditSubject("pole/test-target", TargetId, "lab", null)],
        [AuditChange.WithValues("displayName", "old", "new")]);
}
