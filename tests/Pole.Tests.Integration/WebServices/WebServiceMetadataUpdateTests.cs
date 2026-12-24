// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Deployments;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceMetadataUpdateTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string ApplyRequested = "pole.resource-deployments/v1/resource-deployment-reconciliation-requested";
    private const string Updated = "pole.web-services/v1/web-service-updated";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_after_reconciliation_claim_is_accepted_and_keeps_the_active_claim(
        bool configurationChanged)
    {
        var service = await CreatePrivateServiceAsync();
        var initial = await LoadDeploymentAsync(service.Id);
        var pending = initial.MarkRuntimeCellReady(initial.UpdatedAtUtc);
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == pending.Id, pending);
        var requestedBefore = await DbContext.CountOutboxMessagesAsync(Data.TenantId, ApplyRequested);
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        ResourceDeployment? claimed = null;
        LoadResourceDeploymentSet interleavedLoad = async (request, ct) =>
        {
            var snapshot = await load(
                new LoadResourceDeploymentSetRequest(
                    TenantId: request.TenantId,
                    ResourceType: request.ResourceType,
                    ResourceId: request.ResourceId),
                cancellationToken: ct);
            if (claimed is not null)
                return snapshot;
            var lease = await Services.GetRequiredService<ClaimResourceDeployment>()(
                request.TenantId,
                pending.Id,
                pending.RuntimeCellId,
                pending.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                ct);
            Assert.NotNull(lease);
            claimed = await LoadDeploymentAsync(service.Id, ct);
            return snapshot;
        };
        var handler = ActivatorUtilities.CreateInstance<UpdateWebServiceHandler>(Services, interleavedLoad);
        var spec = service.Spec.ToDto();
        if (configurationChanged)
            spec = ChangeEnvironment(spec);

        var result = await handler.HandleAsync(
            new UpdateWebServiceRequest(
                service.Id,
                new UpdateWebServiceRequestBody(spec, ["metadata"], service.Exposure.Mode, service.ActiveRevision),
                service.TenantId,
                Data.User));

        var accepted = Assert.IsType<UpdateWebServiceResponse>(result.Value);
        Assert.Equal(service.ActiveRevision + 1, accepted.ResourceRevision);

        var saved = await LoadDeploymentAsync(service.Id);
        var activeClaim = Assert.IsType<ResourceDeployment>(claimed);
        // Only a physical change needs a new generation; the running reconciliation keeps its claim either way.
        Assert.Equal(pending.DesiredGeneration + (configurationChanged ? 1 : 0), saved.DesiredGeneration);
        Assert.Equal(activeClaim.State, saved.State);
        Assert.IsType<ReconcilingResourceDeploymentState>(saved.State);
        Assert.Equal(service.ActiveRevision + 1, saved.ResourceRevision);
        Assert.Equal(requestedBefore, await DbContext.CountOutboxMessagesAsync(Data.TenantId, ApplyRequested));
        Assert.Equal(1, await DbContext.CountOutboxMessagesAsync(Data.TenantId, Updated));
        var stored = await Fixture.Database.WebServices().Find(item => item.Id == service.Id).SingleAsync();
        Assert.Equal(saved.ResourceRevision, stored.ActiveRevision);
        Assert.True(stored.Tags.SetEquals(["metadata"]));
        Assert.Equal(
            2,
            await Fixture.Database.WebServiceReleases().CountDocumentsAsync(item => item.WebServiceId == service.Id));

        await Services.GetRequiredService<PersistResourceDeploymentSuccess>()(
            activeClaim,
            pending.DesiredGeneration,
            ResourceDeploymentOperation.Apply,
            []);
        var completed = await LoadDeploymentAsync(service.Id);
        // Completing the old generation must not report the new configuration as applied.
        if (configurationChanged)
            Assert.Equal(
                saved.DesiredGeneration,
                Assert.IsType<PendingResourceDeploymentState>(completed.State).Generation);
        else
            Assert.IsType<AppliedResourceDeploymentState>(completed.State);
        Assert.Equal(saved.ResourceRevision, completed.ResourceRevision);
        Assert.Equal(saved.DesiredGeneration, completed.DesiredGeneration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_that_changes_nothing_records_only_an_audit_entry(bool deploymentSettings)
    {
        var service = await CreatePrivateServiceAsync();
        var deployment = await LoadDeploymentAsync(service.Id);
        var auditBefore = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, service.Id);

        if (deploymentSettings)
        {
            var result = await Mediator.Send(
                new UpdateWebServiceDeploymentRequest(
                    service.Id,
                    deployment.Id,
                    new UpdateWebServiceDeploymentBody(
                        deployment.FixedReplicas,
                        deployment.ResolvedPlacement.Compute.ComputeProfileId),
                    service.TenantId,
                    Data.User));
            Assert.Equal(deployment.DesiredGeneration, result.AssertSuccess().DesiredGeneration);
        }
        else
        {
            var result = await Mediator.Send(
                new UpdateWebServiceRequest(
                    service.Id,
                    new UpdateWebServiceRequestBody(
                        service.Spec.ToDto(),
                        service.Tags,
                        service.Exposure.Mode,
                        service.ActiveRevision),
                    service.TenantId,
                    Data.User));
            Assert.Equal(service.ActiveRevision, result.AssertSuccess().ResourceRevision);
        }

        await AssertUnchangedAsync(service, deployment);
        var added = Assert.Single(
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, service.Id)).Skip(auditBefore.Count));
        Assert.Equal(
            deploymentSettings ? "pole/web-service.deployment-updated" : "pole/web-service.updated",
            added.ActionId);
        Assert.Empty(added.Changes);
        Assert.Equal(0, await DbContext.CountOutboxMessagesAsync(Data.TenantId, Updated));
    }

    private async Task AssertUnchangedAsync(WebService service, ResourceDeployment deployment)
    {
        var stored = await Fixture.Database.WebServices().Find(item => item.Id == service.Id).SingleAsync();
        var current = await LoadDeploymentAsync(service.Id);
        Assert.Equal((service.Revision, service.ActiveRevision), (stored.Revision, stored.ActiveRevision));
        Assert.Equal(
            (deployment.Revision, deployment.DesiredGeneration, deployment.ResourceRevision),
            (current.Revision, current.DesiredGeneration, current.ResourceRevision));
        Assert.Equal(
            1,
            await Fixture.Database.WebServiceReleases().CountDocumentsAsync(item => item.WebServiceId == service.Id));
    }

    private async Task<WebService> CreatePrivateServiceAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var request = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            request with
            {
                Body = request.Body with { Exposure = WebServiceExposureMode.Private },
            })).AssertSuccess();
        return await Fixture.Database.WebServices().Find(item => item.Id == created.WebServiceId).SingleAsync();
    }

    private Task<ResourceDeployment> LoadDeploymentAsync(string serviceId, CancellationToken ct = default) =>
        DbContext.ResourceDeployments.Find(item => item.ResourceId == serviceId).SingleAsync(ct);

    private static WebServiceSpecDto ChangeEnvironment(WebServiceSpecDto spec) => spec with
    {
        Config = spec.Config with
        {
            EnvironmentVariables = spec.Config.EnvironmentVariables.SetItem("MODE", "changed"),
        },
    };
}
