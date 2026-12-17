// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class PlatformAuditRecordTests
{
    [Fact]
    public void Record_round_trips_without_tenant_or_visibility()
    {
        var record = Create(AuditTestData.PlatformRequest([AuditChange.WithValues("displayName", "old", "new")]));

        var document = record.ToBsonDocument();
        var restored = BsonSerializer.Deserialize<PlatformAuditRecord>(document);

        Assert.Equal(
            [
                "_id", "ActionId", "OccurredAtUtc", "ExpiresAtUtc", "TraceId", "CorrelationId", "Subjects", "Actor",
                "Changes",
            ],
            document.Names);
        Assert.Equal(BsonType.ObjectId, document["_id"].BsonType);
        Assert.Equal(new BsonArray { "actor", "user" }, document["Actor"]["_t"].AsBsonArray);
        Assert.Equal(BsonNull.Value, document["Subjects"][0]["ResourceGroupId"]);
        Assert.Equal(record with { Subjects = [], Changes = [] }, restored with { Subjects = [], Changes = [] });
        Assert.Equal(record.Subjects, restored.Subjects);
        Assert.Equal(record.Changes, restored.Changes);
    }

    [Fact]
    public void Subject_in_a_resource_group_is_rejected()
    {
        var request = AuditTestData.PlatformRequest(
            subjects: [new AuditSubject("pole/test-target", "target-1", "lab", "507f1f77bcf86cd799439013")]);

        var additional = AuditTestData.PlatformRequest(
            subjects: [new AuditSubject("pole/test-target", "target-1", "lab", null, ["507f1f77bcf86cd799439013"])]);

        var error = Assert.Throws<InvalidOperationException>(() => Create(request));

        Assert.Contains("has a subject in a resource group", error.Message);
        Assert.Contains(
            "has a subject in a resource group",
            Assert.Throws<InvalidOperationException>(() => Create(additional)).Message);
    }

    [Fact]
    public void Shared_validation_applies_to_platform_records()
    {
        var disallowed = AuditTestData.PlatformRequest([AuditChange.WithValues("kubeconfig", null, "secret")]);
        var system = AuditTestData.PlatformRequest() with { Actor = new AuditSystemActor("users") };

        Assert.Contains(
            "does not allow values for field 'kubeconfig'",
            Assert.Throws<InvalidOperationException>(() => Create(disallowed)).Message);
        Assert.Contains(
            "malformed type or ID",
            Assert.Throws<InvalidOperationException>(() => Create(system)).Message);
        Assert.Equal(
            [new AuditChangeRecord("kubeconfig", null)],
            Create(AuditTestData.PlatformRequest([AuditChange.Named("kubeconfig")])).Changes);
    }

    private static PlatformAuditRecord Create(AppendPlatformAuditRecordRequest request) =>
        PlatformAuditRecordFactory.Create(
            request,
            AuditTestData.PlatformCatalog().Resolve(AuditTestData.PlatformActionId),
            AuditTestData.Stamp);
}
