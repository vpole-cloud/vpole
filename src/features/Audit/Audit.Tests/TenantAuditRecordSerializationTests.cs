// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class TenantAuditRecordSerializationTests
{
    public static TheoryData<AuditActor, string> Actors => new()
    {
        { new AuditUserActor("user-1", "user@example.test"), "user" },
        { new AuditCredentialActor("pole/web-service-deployment-token", "token-1", "ci"), "credential" },
        {
            new AuditAutomationActor("pole/gitops-source", "source-1", "run-1", new AuditUserActor("user-2", null)),
            "automation"
        },
        { new AuditSystemActor("pole/users"), "system" },
    };

    [Theory]
    [MemberData(nameof(Actors))]
    public void Record_round_trips_with_a_stable_actor_discriminator(AuditActor actor, string discriminator)
    {
        var record = TenantAuditRecordFactory.Create(
            AuditTestData.Request([AuditChange.WithValues("replicas", null, "2")], actor),
            AuditTestData.Catalog().Resolve(AuditTestData.ActionId),
            AuditTestData.Stamp);

        var document = record.ToBsonDocument();
        var restored = BsonSerializer.Deserialize<TenantAuditRecord>(document);

        Assert.Equal(new BsonArray { "actor", discriminator }, document["Actor"]["_t"].AsBsonArray);
        Assert.Equal("ResourceReaders", document["Visibility"].AsString);
        Assert.Equal(BsonType.ObjectId, document["_id"].BsonType);
        Assert.Equal(
            new BsonDocument
            {
                ["Type"] = "pole/test-resource",
                ["Id"] = "507f1f77bcf86cd799439012",
                ["Name"] = "orders",
                ["ResourceGroupId"] = "507f1f77bcf86cd799439013",
            },
            document["Subjects"][0].AsBsonDocument);
        Assert.Equal(record with { Subjects = [], Changes = [] }, restored with { Subjects = [], Changes = [] });
        Assert.Equal(record.Subjects, restored.Subjects);
        Assert.Equal(record.Changes, restored.Changes);
    }
}
