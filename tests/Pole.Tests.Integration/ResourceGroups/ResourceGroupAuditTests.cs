// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Audit.Domain;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.Endpoints;
using Pole.Features.ResourceGroups.Application.IsolationScopes;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceGroups;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceGroupAuditTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private UserAuditActorRecord Actor => new(Data.UserId, Data.UserEmail);

    [Fact]
    public async Task Group_changes_are_recorded_and_unchanged_or_rejected_requests_record_nothing()
    {
        var group = (await Mediator.Send(Data.CreateResourceGroupRequest("audited"))).AssertSuccess();
        var unchanged = await Mediator.Send(
            new UpdateResourceGroupRequest(
                group.Id,
                new UpdateResourceGroupRequestBody(group.Description, group.Tags.ToImmutableHashSet()),
                Data.TenantId,
                Data.User));
        Assert.IsType<ResourceGroupDto>(unchanged.AssertHandlerOutcome().Value);
        var updated = await Mediator.Send(
            new UpdateResourceGroupRequest(
                group.Id,
                new UpdateResourceGroupRequestBody("changed", ImmutableHashSet.Create("home")),
                Data.TenantId,
                Data.User));
        Assert.IsType<ResourceGroupDto>(updated.AssertHandlerOutcome().Value);
        var deleted = await Mediator.Send(new DeleteResourceGroupRequest(group.Id, Data.TenantId, Data.User));
        Assert.True(deleted.AssertHandlerOutcome() is ResourceGroupDeletionCompleted);
        var repeated = await Mediator.Send(new DeleteResourceGroupRequest(group.Id, Data.TenantId, Data.User));
        Assert.True(repeated.AssertHandlerOutcome() is ResourceGroupDeletionError);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, group.Id);
        Assert.Equal(
            ["pole/resource-group.created", "pole/resource-group.updated", "pole/resource-group.deletion-requested"],
            records.Select(record => record.ActionId));
        Assert.All(records, record => Assert.Equal(Actor, record.Actor));
        Assert.All(
            records,
            record => Assert.Equal(
                [new AuditSubjectRecord("pole/resource-group", group.Id, "audited", group.Id, null)],
                record.Subjects));
        Assert.Empty(records[0].Changes);
        Assert.Equal(
            [new AuditChangeRecord("description", null), new AuditChangeRecord("tags", null)],
            records[1].Changes);
        Assert.Empty(records[2].Changes);
    }

    [Fact]
    public async Task A_repeated_deletion_request_for_a_deleting_group_records_nothing()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("deleting"));
        await DbContext.RuntimeCells.InsertOneAsync(
            RuntimeCellFactory.Create(
                group.TenantId,
                group.Id,
                group.DefaultIsolationScopeId,
                "507f1f77bcf86cd799439073",
                "pole-audit-deleting-group",
                RuntimeCellFactory.DefaultOptions));

        var first = await Mediator.Send(new DeleteResourceGroupRequest(group.Id, Data.TenantId, Data.User));
        var second = await Mediator.Send(new DeleteResourceGroupRequest(group.Id, Data.TenantId, Data.User));

        Assert.True(first.AssertHandlerOutcome() is ResourceGroupDeletionRequested);
        Assert.True(second.AssertHandlerOutcome() is ResourceGroupDeletionRequested);
        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, group.Id));
        Assert.Equal("pole/resource-group.deletion-requested", record.ActionId);
    }

    [Fact]
    public async Task Isolation_scope_changes_name_the_group_first_and_rejected_requests_record_nothing()
    {
        var group = (await Mediator.Send(Data.CreateResourceGroupRequest("scoped"))).AssertSuccess();
        var created = await Mediator.Send(
            new CreateIsolationScopeRequest(
                group.Id,
                new CreateIsolationScopeRequestBody("edge"),
                Data.TenantId,
                Data.User));
        var scope = Assert.IsType<IsolationScopeDto>(created.AssertHandlerOutcome().Value);
        var duplicate = await Mediator.Send(
            new CreateIsolationScopeRequest(
                group.Id,
                new CreateIsolationScopeRequestBody("edge"),
                Data.TenantId,
                Data.User));
        Assert.IsType<CreateIsolationScopeError>(duplicate.AssertHandlerOutcome().Value);
        var deleted = await Mediator.Send(
            new DeleteIsolationScopeRequest(group.Id, scope.Id, Data.TenantId, Data.User));
        Assert.True(deleted.AssertHandlerOutcome() is IsolationScopeDeletionCompleted);
        var repeated = await Mediator.Send(
            new DeleteIsolationScopeRequest(group.Id, scope.Id, Data.TenantId, Data.User));
        Assert.True(repeated.AssertHandlerOutcome() is IsolationScopeDeletionError);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, scope.Id);
        Assert.Equal(
            [
                "pole/resource-group.isolation-scope-created",
                "pole/resource-group.isolation-scope-deletion-requested",
            ],
            records.Select(record => record.ActionId));
        Assert.All(records, record => Assert.Equal(Actor, record.Actor));
        Assert.All(
            records,
            record => Assert.Equal(
                [
                    new AuditSubjectRecord("pole/resource-group", group.Id, "scoped", group.Id, null),
                    new AuditSubjectRecord("pole/isolation-scope", scope.Id, scope.Name, group.Id, null),
                ],
                record.Subjects));
        Assert.Equal(3, (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, group.Id)).Count);
    }

    [Fact]
    public async Task A_repeated_deletion_request_for_a_deleting_scope_records_nothing()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("scope-deleting"));
        var scope = IsolationScopeFactory.CreateAdditional(
            group.TenantId,
            group.Id,
            "draining",
            IsolationScopeFactory.DefaultOptions);
        await DbContext.IsolationScopes.InsertOneAsync(scope);
        await DbContext.RuntimeCells.InsertOneAsync(
            RuntimeCellFactory.Create(
                group.TenantId,
                group.Id,
                scope.Id,
                "507f1f77bcf86cd799439075",
                "pole-audit-draining",
                RuntimeCellFactory.DefaultOptions));

        var first = await Mediator.Send(new DeleteIsolationScopeRequest(group.Id, scope.Id, Data.TenantId, Data.User));
        var second = await Mediator.Send(
            new DeleteIsolationScopeRequest(group.Id, scope.Id, Data.TenantId, Data.User));

        Assert.True(first.AssertHandlerOutcome() is IsolationScopeDeletionRequested);
        Assert.False(second.AssertHandlerOutcome() is IsolationScopeDeletionCompleted);
        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, scope.Id));
        Assert.Equal("pole/resource-group.isolation-scope-deletion-requested", record.ActionId);
    }

    [Fact]
    public async Task A_runtime_cell_retry_is_recorded_and_a_rejected_retry_is_not()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("cells"));
        var cell = RuntimeCellFactory.Create(
            group.TenantId,
            group.Id,
            group.DefaultIsolationScopeId,
            "507f1f77bcf86cd799439074",
            "pole-audit-cell",
            RuntimeCellFactory.DefaultOptions);
        var failedAtUtc = cell.UpdatedAtUtc;
        await DbContext.RuntimeCells.InsertOneAsync(
            cell.MarkFailed(
                cell.DesiredGeneration,
                RuntimeCellOperation.Reconciliation,
                "test-failure",
                "Injected failure.",
                failedAtUtc,
                failedAtUtc));

        var retried = await Mediator.Send(
            new RetryRuntimeCellRequest(group.Id, cell.Id, Data.TenantId, Data.User));
        var rejected = await Mediator.Send(
            new RetryRuntimeCellRequest(group.Id, cell.Id, Data.TenantId, Data.User));

        Assert.IsType<RuntimeCellDto>(retried.AssertHandlerOutcome().Value);
        Assert.IsType<RetryRuntimeCellError>(rejected.AssertHandlerOutcome().Value);
        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, cell.Id));
        Assert.Equal("pole/resource-group.runtime-cell-retried", record.ActionId);
        Assert.Equal(Actor, record.Actor);
        Assert.Equal(
            [
                new AuditSubjectRecord("pole/resource-group", group.Id, "cells", group.Id, null),
                new AuditSubjectRecord("pole/runtime-cell", cell.Id, "pole-audit-cell", group.Id, null),
            ],
            record.Subjects);
        Assert.Equal(
            [new AuditChangeRecord("operation", new AuditChangeValuesRecord(null, "reconciliation"))],
            record.Changes);
    }
}
