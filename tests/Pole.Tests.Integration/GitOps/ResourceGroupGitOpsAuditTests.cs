// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class ResourceGroupGitOpsAuditTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task Runs_record_group_and_scope_changes_and_no_op_runs_record_nothing()
    {
        var created = await Apply(Snapshot("first"));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, created.Status);
        var unchanged = await Apply(Snapshot("first"));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, unchanged.Status);
        var updated = await Apply(Snapshot("second"));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, updated.Status);
        var group = await DbContext.ResourceGroups
            .Find(item => item.TenantId == Data.TenantId && item.Name == "audited-group")
            .SingleAsync();
        var scope = await DbContext.IsolationScopes
            .Find(item => item.TenantId == Data.TenantId && item.Name == "audited-scope")
            .SingleAsync();

        var removal = await ConfirmRemovalAsync(GroupOnly("second"), "remove-scope");

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, group.Id);
        Assert.Equal(
            [
                "pole/resource-group.created",
                "pole/resource-group.isolation-scope-created",
                "pole/resource-group.updated",
                "pole/resource-group.isolation-scope-deletion-requested",
            ],
            records.Select(record => record.ActionId));
        Assert.Equal(
            [created.Context!.RunId, created.Context.RunId, updated.Context!.RunId, removal.Id],
            records.Select(record => Assert.IsType<AutomationAuditActorRecord>(record.Actor).RunId));
        Assert.All(
            records,
            record => Assert.Equal(
                new AutomationAuditActorRecord(
                    "pole/gitops-source",
                    source,
                    ((AutomationAuditActorRecord)record.Actor).RunId,
                    null),
                record.Actor));
        Assert.Equal([new AuditChangeRecord("description", null)], records[2].Changes);
        Assert.Equal(
            [
                new AuditSubjectRecord("pole/resource-group", group.Id, "audited-group", group.Id, null),
                new AuditSubjectRecord("pole/isolation-scope", scope.Id, "audited-scope", group.Id, null),
            ],
            records[3].Subjects);
    }

    [Fact]
    public async Task A_confirmed_removal_records_the_group_deletion_by_its_run()
    {
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(GroupOnly("only"))).Status);
        var group = await DbContext.ResourceGroups
            .Find(item => item.TenantId == Data.TenantId && item.Name == "audited-group")
            .SingleAsync();

        var removal = await ConfirmRemovalAsync([], "remove-group");

        var deletion = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, group.Id),
            record => record.ActionId == "pole/resource-group.deletion-requested");
        Assert.Equal(new AutomationAuditActorRecord("pole/gitops-source", source, removal.Id, null), deletion.Actor);
    }

    private static ManifestFile[] Snapshot(string description) =>
    [
        new(
            "scope.yaml",
            """
            apiVersion: gitops.vpole.cloud/v1alpha1
            kind: IsolationScope
            metadata:
              name: audited-scope
            spec:
              resourceGroup: audited-group
            """),
        .. GroupOnly(description),
    ];

    private static ManifestFile[] GroupOnly(string description) =>
    [
        new(
            "group.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceGroup
              metadata:
                name: audited-group
              spec:
                description: {{description}}
              """),
    ];
}
