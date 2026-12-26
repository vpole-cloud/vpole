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
public sealed class AppendTenantAuditRecordTests(
    AuditMongoFixture fixture
) : IAsyncLifetime
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceId = "507f1f77bcf86cd799439012";

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Record_commits_with_the_change_and_keeps_trace_and_expiry()
    {
        await using var services = fixture.CreateServices(retentionDays: 30);
        var append = services.GetRequiredService<AppendTenantAuditRecord>();
        var changes = Changes();
        var before = DateTime.UtcNow.AddSeconds(-1);

        using (TraceContext.Push(TraceContext.Create("0af7651916cd43dd8448eb211c80319c", "corr-commit")))
        {
            await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await changes.InsertOneAsync(
                    transaction.Session,
                    new BsonDocument("_id", ResourceId),
                    cancellationToken: ct);
                await append(Request(TenantId), transaction.Session, ct);
                return transaction.Commit("committed");
            });
        }

        var record = Assert.Single(await fixture.Records.Find(FilterDefinition<TenantAuditRecord>.Empty).ToListAsync());
        Assert.Equal(1, await changes.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.Equal(TenantId, record.TenantId);
        Assert.Equal(AuditMongoFixture.ActionId, record.ActionId);
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", record.TraceId);
        Assert.Equal("corr-commit", record.CorrelationId);
        Assert.InRange(record.OccurredAtUtc, before, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal(record.OccurredAtUtc.AddDays(30), record.ExpiresAtUtc);
        Assert.Equal([new AuditChangeRecord("replicas", new AuditChangeValuesRecord("1", "2"))], record.Changes);
    }

    [Fact]
    public async Task Aborted_change_leaves_neither_the_change_nor_a_record()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecord>();
        var changes = Changes();

        await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
        {
            await changes.InsertOneAsync(
                transaction.Session,
                new BsonDocument("_id", ResourceId),
                cancellationToken: ct);
            await append(Request(TenantId), transaction.Session, ct);
            return transaction.Abort("conflict");
        });

        Assert.Equal(0, await changes.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.Equal(0, await fixture.Records.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Fact]
    public async Task Failed_change_rolls_back_its_record()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecord>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await append(Request(TenantId), transaction.Session, ct);
                throw new InvalidOperationException("Change failed after its record.");
            }));

        Assert.Equal(0, await fixture.Records.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Fact]
    public async Task Retried_transaction_writes_one_record()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecord>();
        var changes = Changes();
        await changes.InsertOneAsync(new BsonDocument { ["_id"] = ResourceId, ["Revision"] = 0 });
        var attempts = 0;

        await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
        {
            attempts++;
            await append(Request(TenantId), transaction.Session, ct);
            if (attempts == 1)
                // A write committed after the transaction's snapshot makes its own write a transient conflict.
                await changes.UpdateOneAsync(
                    new BsonDocument("_id", ResourceId),
                    new BsonDocument("$inc", new BsonDocument("Revision", 1)),
                    cancellationToken: ct);

            await changes.UpdateOneAsync(
                transaction.Session,
                new BsonDocument("_id", ResourceId),
                new BsonDocument("$inc", new BsonDocument("Revision", 10)),
                cancellationToken: ct);
            return transaction.Commit("committed");
        });

        Assert.Equal(2, attempts);
        Assert.Equal(1, await fixture.Records.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Fact]
    public async Task A_batch_commits_or_rolls_back_with_the_change_and_validates_every_record_first()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecords>();
        var second = Request(TenantId) with { Changes = [AuditChange.WithValues("replicas", "2", "3")] };

        await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
        {
            await append([Request(TenantId), second], transaction.Session, ct);
            await append([], transaction.Session, ct);
            return transaction.Commit("committed");
        });
        await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
        {
            await append([Request(TenantId)], transaction.Session, ct);
            return transaction.Abort("conflict");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await append(
                    [Request(TenantId), Request(TenantId) with { ActionId = "pole/test-resource.unknown" }],
                    transaction.Session,
                    ct);
                return transaction.Commit("committed");
            }));
        using var session = await fixture.Client.StartSessionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => append([Request(TenantId)], session));

        var records = await fixture.Records.Find(FilterDefinition<TenantAuditRecord>.Empty).ToListAsync();
        Assert.Equal(["2", "3"], records.Select(record => Assert.Single(record.Changes).Values!.After!).Order());
        Assert.Equal(2, records.Select(record => record.Id).Distinct().Count());
    }

    [Fact]
    public async Task Append_outside_a_transaction_is_rejected()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecord>();
        using var session = await fixture.Client.StartSessionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => append(Request(TenantId), session));

        Assert.Equal(0, await fixture.Records.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Fact]
    public async Task Invalid_record_is_rejected_before_writing()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecord>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await append(
                    Request(TenantId) with { Changes = [AuditChange.WithValues("environmentVariables", null, "x")] },
                    transaction.Session,
                    ct);
                return transaction.Commit("committed");
            }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await append(
                    Request(TenantId) with { ActionId = "pole/test-resource.unknown" },
                    transaction.Session,
                    ct);
                return transaction.Commit("committed");
            }));

        Assert.Equal(0, await fixture.Records.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Fact]
    public async Task Migration_creates_expiry_and_history_indexes()
    {
        var indexes = await (await fixture.Records.Indexes.ListAsync()).ToListAsync();
        var byName = indexes.ToDictionary(index => index["name"].AsString);

        Assert.Equal(0, byName[TenantAuditRecordIndexesMigration.ExpiryIndexName]["expireAfterSeconds"].ToInt32());
        Assert.Equal(
            new BsonDocument { ["TenantId"] = 1, ["OccurredAtUtc"] = -1, ["_id"] = -1 },
            byName[TenantAuditRecordIndexesMigration.TenantHistoryIndexName]["key"].AsBsonDocument);
        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = 1, ["Subjects.Type"] = 1, ["Subjects.Id"] = 1, ["OccurredAtUtc"] = -1, ["_id"] = -1,
            },
            byName[TenantAuditRecordIndexesMigration.ResourceTimelineIndexName]["key"].AsBsonDocument);
    }

    [Fact]
    public async Task Resource_timeline_matches_type_and_id_on_one_subject_within_one_tenant()
    {
        await using var services = fixture.CreateServices();
        var append = services.GetRequiredService<AppendTenantAuditRecord>();
        const string otherTenantId = "507f1f77bcf86cd799439021";
        var crossed = Request(TenantId) with
        {
            Subjects =
            [
                new AuditSubject("pole/other-resource", ResourceId, "other", null),
                new AuditSubject("pole/test-resource", "507f1f77bcf86cd799439099", "unrelated", null),
            ],
        };
        foreach (var request in new[] { Request(TenantId), Request(otherTenantId), crossed })
            await fixture.Transactions.InvokeOutcomeAsync<string>(async (transaction, ct) =>
            {
                await append(request, transaction.Session, ct);
                return transaction.Commit("committed");
            });

        var filter = new BsonDocument
        {
            ["TenantId"] = TenantId,
            ["Subjects"] = new BsonDocument(
                "$elemMatch",
                new BsonDocument { ["Type"] = "pole/test-resource", ["Id"] = ResourceId }),
        };
        var sort = new BsonDocument { ["OccurredAtUtc"] = -1, ["_id"] = -1 };
        var raw = fixture.Database.GetCollection<BsonDocument>(TenantAuditRecordIndexesMigration.CollectionName);
        var matches = await raw.Find(filter).Sort(sort).ToListAsync();
        var explain = await fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = TenantAuditRecordIndexesMigration.CollectionName,
                    ["filter"] = filter,
                    ["sort"] = sort,
                },
                ["verbosity"] = "queryPlanner",
            });

        var match = Assert.Single(matches);
        Assert.Equal(TenantId, match["TenantId"].AsString);
        var plan = explain["queryPlanner"]["winningPlan"].ToJson();
        Assert.Contains(TenantAuditRecordIndexesMigration.ResourceTimelineIndexName, plan);
        Assert.DoesNotContain("\"SORT\"", plan);
    }

    private IMongoCollection<BsonDocument> Changes() => fixture.Database.GetCollection<BsonDocument>("Changes");

    private static AppendTenantAuditRecordRequest Request(string tenantId) => new(
        tenantId,
        AuditMongoFixture.ActionId,
        new AuditUserActor("user-1", "user@example.test"),
        [new AuditSubject("pole/test-resource", ResourceId, "orders", null)],
        [AuditChange.WithValues("replicas", "1", "2")]);
}
