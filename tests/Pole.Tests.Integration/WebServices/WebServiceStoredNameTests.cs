// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.ContainerRegistries.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Domain;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>A service that was stored before its name was checked cannot be applied, but it can be deleted.</summary>
[Collection(IntegrationTestCollection.Global2)]
public sealed class WebServiceStoredNameTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private readonly FakeKubernetesApi _api = new();
    private k8s.Kubernetes? _kubernetes;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        _kubernetes?.Dispose();
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        _kubernetes = _api.CreateClient();
        services.AddSingleton<IKubernetesClientProvider>(new FixedKubernetesClientProvider(_kubernetes));
        services.AddSingleton<ResolveRuntimeRegistryAccess>((_, _) =>
            throw new InvalidOperationException("The image needs no registry credentials."));
    }

    [Theory]
    [InlineData("My App")]
    [InlineData("a/b")]
    [InlineData("api.v1")]
    public async Task Deletion_finishes_after_the_apply_failed_for_good(string name)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(Data.CreateWebServiceRequest(group.Id))).AssertSuccess();
        await Fixture.Database
            .WebServices()
            .UpdateOneAsync(
                item => item.Id == created.WebServiceId,
                Builders<WebService>.Update.Set(item => item.Name, name));
        await MakeCellReadyAsync(created.Placement.DeploymentId);

        await ReconcileAsync(created.Placement.DeploymentId);

        var failed = Assert.IsType<FailedResourceDeploymentState>(
            (await LoadAsync(created.Placement.DeploymentId)).State);
        Assert.Equal("WebServiceNameInvalid", failed.FailureCode);
        Assert.False(failed.Retryable);

        (await Mediator.Send(new DeleteWebServiceRequest(created.WebServiceId, Data.TenantId, Data.User)))
            .AssertSuccess();
        await ReconcileAsync(created.Placement.DeploymentId);
        Assert.IsType<DeletedResourceDeploymentState>((await LoadAsync(created.Placement.DeploymentId)).State);
        (await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, created.WebServiceId))
            .AssertSuccess();

        Assert.Equal(
            0,
            await Fixture.Database.WebServices().CountDocumentsAsync(item => item.Id == created.WebServiceId));
        Assert.Equal(
            0,
            await DbContext.ResourceDeployments.CountDocumentsAsync(item => item.ResourceId == created.WebServiceId));
        Assert.Equal(
            0,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(item => item.ResourceId == created.WebServiceId));
    }

    private async Task MakeCellReadyAsync(string deploymentId)
    {
        var deployment = await LoadAsync(deploymentId);
        var cell = await DbContext.RuntimeCells.Find(item => item.Id == deployment.RuntimeCellId).SingleAsync();
        await DbContext.RuntimeCells.ReplaceOneAsync(
            item => item.Id == cell.Id,
            cell.MarkReady(cell.DesiredGeneration, cell.UpdatedAtUtc));
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == deploymentId,
            deployment.MarkRuntimeCellReady(deployment.UpdatedAtUtc));
        _api.AddNamespace(cell.KubernetesNamespace);
    }

    private async Task ReconcileAsync(string deploymentId)
    {
        var deployment = await LoadAsync(deploymentId);
        await Services.GetRequiredService<ResourceDeploymentReconciler>()
            .HandleAsync(
                Data.TenantId,
                deploymentId,
                deployment.RuntimeCellId,
                deployment.DesiredGeneration,
                deployment.DesiredOperation);
    }

    private Task<ResourceDeployment> LoadAsync(string deploymentId) =>
        DbContext.ResourceDeployments.Find(item => item.Id == deploymentId).SingleAsync();
}
