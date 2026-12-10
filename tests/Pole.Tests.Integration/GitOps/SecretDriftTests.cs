// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class SecretDriftTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task SecretSameCommitRepairsMetadataAndRotationRemainsNoOpWithoutValueDisclosure()
    {
        var files = SecretSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var secret = await Secrets.Find(item => item.TenantId == Data.TenantId && item.Name == "drift-secret")
            .SingleAsync();
        await Secrets.UpdateOneAsync(
            item => item.Id == secret.Id,
            Builders<Secret>.Update.Set(item => item.Purpose, "manual purpose").Inc(item => item.Revision, 1));
        var repaired = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, repaired.Status);
        Assert.Equal(secret.Purpose, (await Secrets.Find(item => item.Id == secret.Id).SingleAsync()).Purpose);
        var queries = Services.GetRequiredService<GitRepositoryQueries>();
        var operations = await queries.OperationsAsync(Data.TenantId, source, repaired.Context!.RunId, 1, 20, default);
        var plan = operations!.Items.Single(item => item.Kind == "Secret").Plan!;
        Assert.Equal(GitPlannedAction.Update, plan.Action);
        Assert.Equal<string>(["configuration.purpose"], plan.ChangedFields);

        await Supply("rotation-value-must-stay-private");
        var rotated = await Secrets.Find(item => item.Id == secret.Id).SingleAsync();
        var events = await BusinessEvents();
        var unchanged = await Apply(files);
        var after = await Secrets.Find(item => item.Id == secret.Id).SingleAsync();
        Assert.Equal(rotated.Revision, after.Revision);
        Assert.Equal(rotated.UpdatedAtUtc, after.UpdatedAtUtc);
        Assert.Equal(rotated.CurrentVersion, after.CurrentVersion);
        Assert.Equal(events, await BusinessEvents());
        var run = await queries.RunAsync(Data.TenantId, source, unchanged.Context!.RunId, default);
        Assert.Equal(RepositoryRunStatus.AlreadyCurrent, run!.Status);
        Assert.Equal(new RepositoryOperationSummary(0, 0, 2, 0, 0, null), run.Operations);
        var inventory = await Inventory.Find(item => item.ResourceId == secret.Id).SingleAsync();
        Assert.DoesNotContain("rotation-value", inventory.Projections.Applied!.ProjectionJson);
        Assert.DoesNotContain("currentVersion", inventory.Projections.Applied.ProjectionJson);

        // The run declares the secret without values and repairs the purpose by name; the user supplies values.
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, secret.Id);
        Assert.Equal(
            ["pole/secret.created", "pole/secret.updated", "pole/secret.rotated"],
            records.Select(record => record.ActionId));
        Assert.Equal([new AuditChangeRecord("version", new AuditChangeValuesRecord(null, "0"))], records[0].Changes);
        Assert.Equal([new AuditChangeRecord("purpose", null)], records[1].Changes);
        Assert.Equal(
            new AutomationAuditActorRecord("pole/gitops-source", source, repaired.Context.RunId, null),
            records[1].Actor);
        Assert.Equal([new AuditChangeRecord("version", new AuditChangeValuesRecord("0", "1"))], records[2].Changes);
        Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), records[2].Actor);
    }

    [Fact]
    public async Task SecretRemovalIsRecordedByTheConfirmedRun()
    {
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(SecretSnapshot())).Status);
        var secret = await Secrets.Find(item => item.TenantId == Data.TenantId && item.Name == "drift-secret")
            .SingleAsync();

        var removal = await ConfirmRemovalAsync(GroupSnapshot(), "remove-secret");

        Assert.Equal(0, await Secrets.CountDocumentsAsync(item => item.Id == secret.Id));
        var deleted = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, secret.Id),
            record => record.ActionId == "pole/secret.deleted");
        Assert.Equal(new AutomationAuditActorRecord("pole/gitops-source", source, removal.Id, null), deleted.Actor);
    }
}
