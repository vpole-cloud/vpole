// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Application.Endpoints.Sources.Previews;
using Pole.Features.GitOps.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class GitOpsSourceAuditTests(
    MongoReplicaSetFixture fixture
) : RepositorySourceApiTestBase(fixture)
{
    [Fact]
    public async Task Source_changes_are_recorded_once_with_the_requesting_user()
    {
        var key = Guid.NewGuid();
        var source = await Create(key, files: []);
        using (var replay = await Client.PostAsJsonAsync(Root + "/", Body(key)))
            Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        await Run(source.Id);

        var requestKey = Guid.NewGuid();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var sync = await Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/sync",
                new SyncRepositorySourceBody((await Read(source.Id))!.Revision, requestKey));
            Assert.Equal(HttpStatusCode.Accepted, sync.StatusCode);
        }

        await Run(source.Id);
        await Ok(
            Client.PutAsJsonAsync(
                $"{Root}/{source.Id}",
                new UpdateRepositorySourceBody(await RevisionAsync(source.Id), 300, GitPrunePolicy.Retain)));
        await Ok(
            Client.PutAsJsonAsync(
                $"{Root}/{source.Id}",
                new UpdateRepositorySourceBody(await RevisionAsync(source.Id), 600, GitPrunePolicy.Prune)));
        await Ok(
            Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/pause",
                new PauseRepositorySourceBody(await RevisionAsync(source.Id))));
        await Ok(
            Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/pause",
                new PauseRepositorySourceBody(await RevisionAsync(source.Id))));
        await Ok(
            Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/resume",
                new ResumeRepositorySourceBody(await RevisionAsync(source.Id))));
        await Run(source.Id);
        await Ok(
            Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/pause",
                new PauseRepositorySourceBody(await RevisionAsync(source.Id))));
        var revision = await RevisionAsync(source.Id);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var deleted = await Client.DeleteAsync($"{Root}/{source.Id}?expectedRevision={revision}");
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        var stored = await Fixture.Database
            .GetCollection<RepositorySource>("GitRepositorySources")
            .Find(item => item.Id == source.Id)
            .SingleAsync();
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, source.Id);
        Assert.Equal(
            [
                "pole/gitops-source.created",
                "pole/gitops-source.sync-requested",
                "pole/gitops-source.updated",
                "pole/gitops-source.paused",
                "pole/gitops-source.resumed",
                "pole/gitops-source.paused",
                "pole/gitops-source.deleted",
            ],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(AuditRecordVisibility.ResourceReaders, record.Visibility);
                Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
                Assert.Equal(
                    [new AuditSubjectRecord("pole/gitops-source", source.Id, stored.DisplayUrl, null, null)],
                    record.Subjects);
            });
        Assert.Equal(
            [
                new AuditChangeRecord("branch", new AuditChangeValuesRecord(null, "main")),
                new AuditChangeRecord("pollIntervalSeconds", new AuditChangeValuesRecord(null, "300")),
                new AuditChangeRecord("prune", new AuditChangeValuesRecord(null, "Retain")),
            ],
            records[0].Changes);
        Assert.Equal(
            [
                new AuditChangeRecord("pollIntervalSeconds", new AuditChangeValuesRecord("300", "600")),
                new AuditChangeRecord("prune", new AuditChangeValuesRecord("Retain", "Prune")),
            ],
            records[2].Changes);
    }

    [Fact]
    public async Task Preview_confirmation_is_recorded_once_and_preview_creation_is_not()
    {
        var source = await Create(files: []);
        await Run(source.Id);
        using var created = await Client.PostAsJsonAsync(
            $"{Root}/{source.Id}/previews",
            new { intent = "Detach", expectedRevision = await RevisionAsync(source.Id) });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var preview = (await created.Content.ReadFromJsonAsync<LifecyclePreviewView>())!;
        string? runId = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var approved = await Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/previews/{preview.Id}/confirm",
                new { expectedRevision = preview.Revision });
            Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
            runId = (await approved.Content.ReadFromJsonAsync<ConfirmLifecyclePreviewResponse>())!.RunId;
        }

        var record = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, source.Id),
            item => item.ActionId != "pole/gitops-source.created");
        Assert.Equal("pole/gitops-source.preview-confirmed", record.ActionId);
        Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
        Assert.Equal(
            [
                new AuditChangeRecord("intent", new AuditChangeValuesRecord(null, "detach")),
                new AuditChangeRecord("run", new AuditChangeValuesRecord(null, runId)),
            ],
            record.Changes);
    }

    [Fact]
    public async Task Pausing_a_paused_source_that_still_has_work_is_recorded()
    {
        var source = await Create();
        await Run(source.Id);
        await Ok(
            Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/pause",
                new PauseRepositorySourceBody(await RevisionAsync(source.Id))));
        repository.Publish("repo", []);
        using var created = await Client.PostAsJsonAsync(
            $"{Root}/{source.Id}/previews",
            new { intent = "ResourceChanges", expectedRevision = await RevisionAsync(source.Id) });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var preview = (await created.Content.ReadFromJsonAsync<LifecyclePreviewView>())!;
        using (var approved = await Client.PostAsJsonAsync(
                   $"{Root}/{source.Id}/previews/{preview.Id}/confirm",
                   new { expectedRevision = preview.Revision }))
            Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);

        // The second pause stops the confirmed work, so it is a recorded change.
        await Ok(
            Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/pause",
                new PauseRepositorySourceBody(await RevisionAsync(source.Id))));

        Assert.Equal(
            [
                "pole/gitops-source.created",
                "pole/gitops-source.paused",
                "pole/gitops-source.preview-confirmed",
                "pole/gitops-source.paused",
            ],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, source.Id)).Select(record => record.ActionId));
    }

    private async Task<long> RevisionAsync(string source) => (await Read(source))!.Revision;

    private static async Task Ok(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
