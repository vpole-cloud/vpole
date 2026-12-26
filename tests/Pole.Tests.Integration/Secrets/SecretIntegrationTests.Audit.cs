// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Secrets;

public sealed partial class SecretIntegrationTests
{
    [Fact]
    public async Task Accepted_secret_changes_are_recorded_without_values_and_refused_changes_are_not()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("secret-audit"));
        var created = Assert.IsType<SecretMetadata>(
            (await Mediator.Send(
                new CreateSecretRequest(
                    new CreateSecretBody(
                        group.Id,
                        group.DefaultIsolationScopeId,
                        "audited",
                        "tests",
                        new Dictionary<string, string> { ["password"] = "first-value" }),
                    Data.TenantId,
                    Data.User))).AssertHandlerOutcome()
            .Value);
        var stale = await Mediator.Send(
            new RotateSecretRequest(
                created.Id,
                new RotateSecretBody(7, new Dictionary<string, string> { ["password"] = "stale-value" }),
                Data.TenantId,
                Data.User));
        Assert.IsType<SecretVersionConflict>(stale.AssertHandlerOutcome().Value);
        Assert.IsType<SecretMetadata>(
            (await Mediator.Send(
                new RotateSecretRequest(
                    created.Id,
                    new RotateSecretBody(
                        1,
                        new Dictionary<string, string> { ["password"] = "second-value", ["user"] = "u" }),
                    Data.TenantId,
                    Data.User))).AssertHandlerOutcome()
            .Value);

        var consumer = await Consumer(group);
        var bind = new BindSecretRequest(
            created.Id,
            new BindSecretBody(
                "pole/web-service",
                consumer.ResourceId,
                false,
                [consumer.Id],
                new Dictionary<string, string> { ["password"] = "APP_PASSWORD" }),
            Data.TenantId,
            Data.User);
        Assert.IsType<SecretMetadata>((await Mediator.Send(bind)).AssertHandlerOutcome().Value);
        Assert.IsType<SecretConsumerAlreadyBound>((await Mediator.Send(bind)).AssertHandlerOutcome().Value);
        Assert.IsType<SecretBindingsRemain>(
            (await Mediator.Send(new DeleteSecretRequest(created.Id, Data.TenantId, Data.User))).AssertHandlerOutcome()
            .Value);
        var binding = (await Fixture.Database
            .GetCollection<Secret>("Secrets")
            .Find(item => item.Id == created.Id)
            .SingleAsync()).Bindings.Single();
        var detach = new DetachSecretBindingRequest(created.Id, binding.Id, Data.TenantId, Data.User);
        Assert.IsType<SecretMetadata>((await Mediator.Send(detach)).AssertHandlerOutcome().Value);
        Assert.IsType<SecretMetadata>((await Mediator.Send(detach)).AssertHandlerOutcome().Value);
        Assert.IsType<SecretDeleted>(
            (await Mediator.Send(new DeleteSecretRequest(created.Id, Data.TenantId, Data.User))).AssertHandlerOutcome()
            .Value);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, created.Id);
        Assert.Equal(
            [
                "pole/secret.created",
                "pole/secret.rotated",
                "pole/secret.bound",
                "pole/secret.detached",
                "pole/secret.deleted",
            ],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record => Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor));
        Assert.All(
            records,
            record => Assert.Equal(
                new AuditSubjectRecord("pole/secret", created.Id, "audited", group.Id, null),
                record.Subjects[0]));
        Assert.Equal([new AuditChangeRecord("version", new AuditChangeValuesRecord(null, "1"))], records[0].Changes);
        Assert.Equal(
            [
                new AuditChangeRecord("version", new AuditChangeValuesRecord("1", "2")),
                new AuditChangeRecord("keyNames", null),
            ],
            records[1].Changes);
        var consumerSubject = new AuditSubjectRecord(
            "pole/web-service",
            consumer.ResourceId,
            "consumer",
            group.Id,
            null);
        Assert.Equal(consumerSubject, records[2].Subjects[1]);
        Assert.Equal(consumerSubject, records[3].Subjects[1]);
        Assert.Empty(records[2].Changes);
        Assert.Equal(
            [records[2].Id, records[3].Id],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, consumer.ResourceId))
            .Select(record => record.Id));

        // Values, mappings and key names never reach a stored document.
        var stored = (await Fixture.Database
                .GetCollection<BsonDocument>("TenantAuditRecords")
                .Find(new BsonDocument("TenantId", Data.TenantId))
                .ToListAsync()).Select(document => document.ToJson())
            .ToList();
        Assert.NotEmpty(stored);
        Assert.All(
            stored,
            json =>
            {
                Assert.DoesNotContain("first-value", json, StringComparison.Ordinal);
                Assert.DoesNotContain("second-value", json, StringComparison.Ordinal);
                Assert.DoesNotContain("APP_PASSWORD", json, StringComparison.Ordinal);
                Assert.DoesNotContain("password", json, StringComparison.Ordinal);
            });
    }
}
