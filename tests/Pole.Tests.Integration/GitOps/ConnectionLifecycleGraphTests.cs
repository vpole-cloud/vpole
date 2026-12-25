// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class ConnectionLifecycleGraphTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task Connection_environment_removal_has_a_confirmable_real_provider_cleanup_graph()
    {
        var files = WebConnectionSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, [AdoptionManifest("ResourceGroup", files)], "remove");
        var outcome = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default);
        Assert.True(
            outcome is GitOperationPreview,
            outcome.Value is GitPreviewRejected blocked ? blocked.Failure.GetType().Name : outcome.Value.ToString());
        var preview = Assert.IsType<GitOperationPreview>(outcome.Value);
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);
        var pending = (await Services.GetRequiredService<GitRepositorySources>()
            .RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
        Assert.True(
            pending.State is GitRunWaitingCleanup,
            string.Join(",", pending.Diagnostics.Select(item => item.Code)));
        Assert.All(
            await WebServices.Find(item => item.TenantId == Data.TenantId).ToListAsync(),
            item => Assert.IsType<DeletingWebServiceLifecycle>(item.Lifecycle));
        var connection = await Connections.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var deletionRecord = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, connection.Id),
            record => record.ActionId == "pole/resource-connection.deletion-requested");
        Assert.Equal(
            new AutomationAuditActorRecord("pole/gitops-source", source, scheduled.RunId, null),
            deletionRecord.Actor);
        foreach (var target in Assert.IsType<DeletingResourceConnection>(connection.Lifecycle).Targets)
            await Services.GetRequiredService<RecordResourceConnectionCleanup>()(
                connection.TenantId,
                connection.Id,
                target.Snapshot.PolicyLocation,
                connection.Generation,
                null);
        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        foreach (var web in await WebServices.Find(item => item.TenantId == Data.TenantId).ToListAsync())
        {
            var deployments = await DbContext.ResourceDeployments.Find(item => item.ResourceId == web.Id).ToListAsync();
            foreach (var deployment in deployments)
            {
                var now = deployment.UpdatedAtUtc.AddSeconds(1);
                var claim = Id();
                var active = deployment.Start(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    now,
                    now.AddMinutes(2));
                await DbContext.ResourceDeployments.ReplaceOneAsync(
                    item => item.Id == deployment.Id,
                    active.Complete(
                        deployment.DesiredGeneration,
                        ResourceDeploymentOperation.Delete,
                        claim,
                        [],
                        now.AddSeconds(1)));
            }

            Assert.IsType<WebServiceDeletionFinalized>(
                (await Services.GetRequiredService<FinalizeWebServiceDeletion>()(web.TenantId, web.Id)).Value);
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var run = (await Services.GetRequiredService<GitRepositorySources>()
                .RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
            if (run.State is GitRunFinished)
                break;
            await ResumeConnectionLifecycleAsync(run);
        }

        var complete = (await Services.GetRequiredService<GitRepositorySources>()
            .RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(complete.State).Completion);
        Assert.Equal(0, complete.ConsecutiveFailures);
        Assert.Equal(
            "ResourceGroup",
            (await Inventory.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Kind);
        var receipts = await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.RunId == complete.Id)
            .ToListAsync();
        Assert.Equal(3, receipts.Count(item => item.Lifecycle?.Step == GitLifecycleStep.BeginRemoval));
        Assert.Equal(3, receipts.Count(item => item.Lifecycle?.Step == GitLifecycleStep.RemovalCompleted));
        Assert.Equal(
            RepositoryExecutionDisposition.NoWork,
            (await Services.GetRequiredService<RepositorySourceJob>()
                .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default)).Disposition);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Manual_or_foreign_connection_blocks_parent_preview_even_when_already_deleting(
        bool foreign,
        bool deleting)
    {
        var files = WebConnectionSnapshot();
        await Apply(files);
        var connection = await Connections.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        if (foreign)
            await Inventory.UpdateOneAsync(
                item => item.ResourceId == connection.Id,
                Builders<ManagedDeclaration>.Update.Set(item => item.SourceId, Id()));
        else
            await Inventory.DeleteOneAsync(item => item.ResourceId == connection.Id);
        if (deleting)
            await Connections.ReplaceOneAsync(
                item => item.Id == connection.Id,
                connection.BeginDeletion(DateTime.UtcNow));
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, [AdoptionManifest("ResourceGroup", files)], "remove");
        var result = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default);
        var rejected = Assert.IsType<GitPreviewRejected>(result.Value);
        // Both ends of the connection are removed, and it is still one blocker.
        Assert.Null(rejected.Resource);
        var blockers = Assert.IsType<GitLifecycleDependencyRetained>(rejected.Failure).Blockers!;
        Assert.Equal(1, blockers.Total);
        var blocker = Assert.Single(blockers.Items);
        Assert.Equal(connection.Id, blocker.Dependent.ResourceId);
        Assert.Equal(
            foreign ? GitLifecycleBlockerManager.AnotherSource : GitLifecycleBlockerManager.Manual,
            blocker.ManagedBy);
        Assert.Equal(deleting ? GitLifecyclePresence.Deleting : GitLifecyclePresence.Active, blocker.Presence);
        Assert.Equal(connection.SourceResourceId, blocker.ManagedOn!.ResourceId);
        Assert.Equal(
            connection.Revision + (deleting ? 1 : 0),
            (await Connections.Find(item => item.Id == connection.Id).SingleAsync()).Revision);
    }

    [Fact]
    public async Task A_connection_added_after_confirmation_is_never_cascaded_by_the_reviewed_parent()
    {
        var files = WebConnectionSnapshot();
        await Apply(files);
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, [AdoptionManifest("ResourceGroup", files)], "remove");
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default)).Value);
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        var web = await WebServices.Find(item => item.TenantId == Data.TenantId && item.Name == "demo-api")
            .SingleAsync();
        var backend = await WebServices.Find(item => item.TenantId == Data.TenantId && item.Name == "backend")
            .SingleAsync();
        var added = await Services.ConnectAsync(
            Data,
            "unreviewed",
            new ResourceReference("WebService", web.Name),
            new ResourceReference("WebService", backend.Name),
            "http");
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);
        var run = (await sources.RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        Assert.IsType<ActiveResourceConnection>(
            (await Connections.Find(item => item.Id == added.Id).SingleAsync()).Lifecycle);
        Assert.All(
            await WebServices.Find(item => item.TenantId == Data.TenantId).ToListAsync(),
            item => Assert.IsNotType<DeletingWebServiceLifecycle>(item.Lifecycle));
    }
}
