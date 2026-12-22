// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Domains.Application.Endpoints;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Deployments.Hostnames;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>
///     The reconciler advances a deployment's revision on its own. A request that carries no expected revision must
///     not fail because that happened between the handler's read and its transaction.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServiceDeploymentRevisionRaceTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const int MaxAttempts = 3;
    private int _reads;

    [Fact]
    public async Task Delete_service_accepts_a_revision_advanced_after_its_read()
    {
        var (service, _) = await CreatePublicServiceAsync();
        var handler = ActivatorUtilities.CreateInstance<DeleteWebServiceHandler>(Services, AdvanceAfterSetRead(times: 1));

        var result = await handler.HandleAsync(new DeleteWebServiceRequest(service.Id, Data.TenantId, Data.User));

        Assert.IsType<DeleteWebServiceResponse>(result.Value);
        Assert.Equal(2, _reads);
        Assert.IsType<DeletingWebServiceLifecycle>((await LoadServiceAsync(service.Id)).Lifecycle);
        Assert.Equal(ResourceDeploymentOperation.Delete, (await LoadDeploymentAsync(service.Id)).DesiredOperation);
    }

    [Fact]
    public async Task Delete_service_reports_the_conflict_without_writes_after_its_last_attempt()
    {
        var (service, _) = await CreatePublicServiceAsync();
        var handler = ActivatorUtilities.CreateInstance<DeleteWebServiceHandler>(
            Services,
            AdvanceAfterSetRead(times: int.MaxValue));

        var result = await handler.HandleAsync(new DeleteWebServiceRequest(service.Id, Data.TenantId, Data.User));

        var error = Assert.IsType<DeleteWebServiceError>(result.Value);
        AssertDeploymentChanged(error.Value);
        Assert.Equal(MaxAttempts, _reads);
        Assert.IsType<ActiveWebServiceLifecycle>((await LoadServiceAsync(service.Id)).Lifecycle);
        Assert.Equal(ResourceDeploymentOperation.Apply, (await LoadDeploymentAsync(service.Id)).DesiredOperation);
    }

    [Fact]
    public async Task Hostname_add_and_delete_accept_a_revision_advanced_after_their_read()
    {
        var (service, deployment) = await CreatePublicServiceAsync();
        var zone = await CreateZoneAsync(deployment.DeploymentTargetId);
        var add = ActivatorUtilities.CreateInstance<AddWebServiceDeploymentHostnameHandler>(
            Services,
            AdvanceAfterExactRead(times: 1));

        var added = await add.HandleAsync(AddRequest(service.Id, deployment.DeploymentId, zone));

        Assert.Equal(2, Assert.IsType<PlacementSummaryDto>(added.Value).Ingress!.Hostnames.Count());
        Assert.Equal(2, _reads);
        var custom = Assert.Single(await LoadCustomBindingsAsync(service.Id));

        _reads = 0;
        var delete = ActivatorUtilities.CreateInstance<DeleteWebServiceDeploymentHostnameHandler>(
            Services,
            AdvanceAfterExactRead(times: 1));
        var removed = await delete.HandleAsync(
            new DeleteWebServiceDeploymentHostnameRequest(
                service.Id,
                deployment.DeploymentId,
                custom.Id,
                Data.TenantId,
                Data.User));

        Assert.Single(Assert.IsType<PlacementSummaryDto>(removed.Value).Ingress!.Hostnames);
        Assert.Equal(2, _reads);
        Assert.Empty(await LoadCustomBindingsAsync(service.Id));
    }

    [Fact]
    public async Task Hostname_add_reports_the_conflict_without_a_binding_after_its_last_attempt()
    {
        var (service, deployment) = await CreatePublicServiceAsync();
        var zone = await CreateZoneAsync(deployment.DeploymentTargetId);
        var add = ActivatorUtilities.CreateInstance<AddWebServiceDeploymentHostnameHandler>(
            Services,
            AdvanceAfterExactRead(times: int.MaxValue));

        var result = await add.HandleAsync(AddRequest(service.Id, deployment.DeploymentId, zone));

        var error = Assert.IsType<WebServiceDeploymentHostnameError>(result.Value);
        AssertDeploymentChanged(error.Value);
        Assert.Equal(MaxAttempts, _reads);
        Assert.Empty(await LoadCustomBindingsAsync(service.Id));
        Assert.Equal(service.ActiveRevision, (await LoadServiceAsync(service.Id)).ActiveRevision);
    }

    private static void AssertDeploymentChanged(object? error) =>
        Assert.IsType<ResourceDeploymentChanged>(Assert.IsType<ResourceDeploymentMutationError>(error).Value);

    private LoadResourceDeploymentSet AdvanceAfterSetRead(int times)
    {
        var load = Services.GetRequiredService<LoadResourceDeploymentSet>();
        return async (request, ct) =>
        {
            var snapshot = await load(request, ct);
            await AdvanceRevisionAsync(request.ResourceId, times, ct);
            return snapshot;
        };
    }

    private LoadExactResourceDeployment AdvanceAfterExactRead(int times)
    {
        var load = Services.GetRequiredService<LoadExactResourceDeployment>();
        return async (request, ct) =>
        {
            var snapshot = await load(request, ct);
            await AdvanceRevisionAsync(request.ResourceId, times, ct);
            return snapshot;
        };
    }

    private async Task AdvanceRevisionAsync(string serviceId, int times, CancellationToken ct)
    {
        if (++_reads > times)
            return;
        var write = await DbContext.ResourceDeployments.UpdateOneAsync(
            item => item.TenantId == Data.TenantId && item.ResourceId == serviceId,
            Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1),
            cancellationToken: ct);
        Assert.Equal(1, write.ModifiedCount);
    }

    private async Task<(WebService Service, PlacementSummaryDto Deployment)> CreatePublicServiceAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var template = Data.CreateWebServiceRequest(group.Id);
        var created = (await Mediator.Send(
            template with
            {
                Body = template.Body with { Exposure = WebServiceExposureMode.Public },
            })).AssertSuccess();
        return (await LoadServiceAsync(created.WebServiceId), Assert.Single(created.Deployments));
    }

    private async Task<string> CreateZoneAsync(string deploymentTargetId)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var outcome = await Mediator.Send(
            new CreateDomainZoneRequest(
                new CreateDomainZoneBody(deploymentTargetId, $"zone-{suffix}", $"zone-{suffix}"),
                Data.TenantId,
                Data.User));
        return Assert.IsType<TenantDomainZoneSnapshot>(outcome.AssertHandlerOutcome().Value).Id;
    }

    private AddWebServiceDeploymentHostnameRequest AddRequest(string serviceId, string deploymentId, string zoneId) =>
        new(
            serviceId,
            deploymentId,
            new AddWebServiceDeploymentHostnameBody(zoneId, "api", "api-hostname"),
            Data.TenantId,
            Data.User);

    private Task<WebService> LoadServiceAsync(string id) =>
        Fixture.Database.WebServices().Find(item => item.Id == id).SingleAsync();

    private Task<ResourceDeployment> LoadDeploymentAsync(string serviceId) =>
        DbContext.ResourceDeployments.Find(item => item.ResourceId == serviceId).SingleAsync();

    private async Task<HostnameBinding[]> LoadCustomBindingsAsync(string serviceId)
    {
        var bindings = await Fixture.Database
            .GetCollection<HostnameBinding>("HostnameBindings")
            .Find(item => item.ResourceId == serviceId)
            .ToListAsync();
        return bindings.Where(item => item.Kind == HostnameBindingKind.Custom).ToArray();
    }
}
