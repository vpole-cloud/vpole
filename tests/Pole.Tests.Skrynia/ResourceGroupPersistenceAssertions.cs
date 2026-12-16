using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.ResourceGroups.Events;
using Pole.SkryniaHarness;
using Xunit;

namespace Pole.Tests.Skrynia;

internal static class ResourceGroupPersistenceAssertions
{
    public static async Task Empty(IMongoDatabase database)
    {
        foreach (var collection in new[] { "ResourceGroups", "IsolationScopes", "OutboxMessages" })
            Assert.Equal(
                0,
                await database.GetCollection<BsonDocument>(collection)
                    .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    public static async Task Linked(
        IMongoDatabase database,
        StagedSignal expected,
        string correlation,
        string traceId)
    {
        var group = await database.GetCollection<ResourceGroup>("ResourceGroups")
            .Find(group => group.Id == expected.GroupId)
            .SingleAsync();
        var scope = await database.GetCollection<IsolationScope>("IsolationScopes")
            .Find(scope => scope.Id == expected.ScopeId)
            .SingleAsync();
        var outbox = await database.GetCollection<OutboxMessage>("OutboxMessages")
            .Find(message => message.Id == expected.OutboxId)
            .SingleAsync();
        Assert.Equal(expected.TenantId, group.TenantId);
        Assert.Equal(expected.TenantId, scope.TenantId);
        Assert.Equal(expected.TenantId, outbox.TenantId);
        Assert.Equal(group.DefaultIsolationScopeId, scope.Id);
        Assert.Equal(group.Id, scope.ResourceGroupId);
        Assert.True(scope.IsDefault);
        Assert.Equal("default", scope.Name);
        Assert.Equal(group.CreatedAtUtc, scope.CreatedAtUtc);
        Assert.Equal(group.UpdatedAtUtc, scope.UpdatedAtUtc);
        Assert.Equal("pole.resource-groups/v1/resource-group-created", outbox.EventType);
        Assert.Equal(expected.EventType, outbox.EventType);
        Assert.Null(outbox.PendingKey);
        var pending = Assert.IsType<PendingOutboxMessageState>(outbox.State);
        Assert.Equal(0, pending.AttemptCount);
        Assert.Null(pending.LastError);
        Assert.Equal(outbox.EnqueuedAtUtc, pending.NextAttemptAtUtc);
        Assert.Equal(correlation, outbox.CorrelationId);
        Assert.Equal(traceId, outbox.TraceId);
        var payload = JsonSerializer.Deserialize<ResourceGroupCreatedEvent>(
            outbox.PayloadJson,
            EventExtensions.SerializerOptions)!;
        Assert.Equal(group.Id, payload.ResourceGroupId);
        Assert.Equal(group.Name, payload.Name);
        Assert.Equal(group.Description, payload.Description);
        Assert.Equal(group.Revision, payload.ResourceRevision);
        Assert.Equal(group.TenantId, payload.EventCore.TenantId);
        Assert.Equal(correlation, payload.EventCore.CorrelationId);
        Assert.Equal(traceId, payload.EventCore.TraceId);
        Assert.Equal(
            new DateTimeOffset(outbox.OccurredAtUtc).ToUnixTimeMilliseconds(),
            new DateTimeOffset(payload.EventCore.OccurredOn).ToUnixTimeMilliseconds());
        foreach (var collection in new[] { "ResourceGroups", "IsolationScopes" })
        {
            var raw = await database.GetCollection<BsonDocument>(collection)
                .Find(new BsonDocument("_id", ObjectId.Parse(collection == "ResourceGroups" ? group.Id : scope.Id)))
                .SingleAsync();
            Assert.Equal(BsonType.ObjectId, raw["_id"].BsonType);
            Assert.Equal(BsonType.ObjectId, raw["TenantId"].BsonType);
        }
    }
}
