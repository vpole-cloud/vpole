// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Gateway;
using Pole.Features.Functions.Application.Runtime.Scaling;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Scaling;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using static Pole.Tests.Integration.FunctionApps.FunctionDeploymentStates;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionServingDuringDeploymentTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_revision_serves_during_a_verification(bool claimed)
    {
        var created = await CreatePromotedAsync();

        await ChangeDeploymentAsync(created, deployment => deployment.RequestVerification(DateTime.UtcNow));
        if (claimed)
            await ChangeDeploymentAsync(created, Claimed);

        await AssertServesAsync(created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_revision_serves_until_an_update_is_promoted(bool claimed)
    {
        var created = await CreatePromotedAsync();

        (await Mediator.Send(
            new UpdateFunctionAppRequest(
                created.FunctionAppId,
                new UpdateFunctionAppRequestBody(RevisionRequest(), []),
                Data.TenantId,
                Data.User))).RequireSuccess();
        // The seeded runtime cell is not ready; with a ready one the update is pending at once.
        await ChangeDeploymentAsync(created, deployment => deployment.MarkRuntimeCellReady(DateTime.UtcNow));
        if (claimed)
            await ChangeDeploymentAsync(created, Claimed);

        Assert.Equal(FunctionAppStatus.Updating, (await AppAsync(created)).Status);
        await AssertServesAsync(created);
    }

    [Fact]
    public async Task Failed_deployment_stops_serving_except_during_its_retries()
    {
        var created = await CreatePromotedAsync();

        await ChangeDeploymentAsync(
            created,
            deployment => Failed(deployment.RequestVerification(DateTime.UtcNow), retryable: true));
        Assert.IsType<FunctionResourcePlacementNotReady>(await PlacementAsync(created));

        // An accepted limit: a retry is pending and reconciling like any other attempt.
        await ChangeDeploymentAsync(created, deployment => deployment.Retry(DateTime.UtcNow));
        await AssertServesAsync(created);
        await ChangeDeploymentAsync(created, deployment => Failed(deployment, retryable: true));
        Assert.IsType<FunctionResourcePlacementNotReady>(await PlacementAsync(created));
    }

    private async Task AssertServesAsync(CreateFunctionAppResponse created)
    {
        var route = await new FunctionRuntimeRouteResolver(
            Services.GetRequiredService<LoadFunctionRuntimeRouteTarget>()).ResolveAsync(
            $"serving-{Data.TenantId}",
            "orders",
            "POST",
            FunctionExposure.Internal);
        Assert.Equal(created.RevisionId, Assert.IsType<ResolvedFunctionHttpRoute>(route.Value).Revision.Id);
        Assert.IsType<FunctionResourcePlacement>(await PlacementAsync(created));
        var targets = await new MongoFunctionScaleTargetSource(
            Services.GetRequiredService<LoadFunctionScaleSubjects>(),
            Services.GetRequiredService<IServiceScopeFactory>()).ListAsync(CancellationToken.None);
        Assert.True(Assert.Single(targets, target => target.Revision.Id == created.RevisionId).IsServing);
    }

    private async Task<object?> PlacementAsync(CreateFunctionAppResponse created) =>
        (await new FunctionResourcePlacementResolver(
            Services.GetRequiredService<LoadExactResourceDeploymentRuntimePlacement>()).ResolveForServingAsync(
            await AppAsync(created))).Value;

    private async Task<CreateFunctionAppResponse> CreatePromotedAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionAppRequest(
                new CreateFunctionAppRequestBody(
                    "serving",
                    $"serving-{Data.TenantId}",
                    group.Id,
                    RevisionRequest(),
                    []),
                Data.TenantId,
                Data.User))).RequireSuccess();
        await ChangeDeploymentAsync(created, Applied);
        (await Services.GetRequiredService<MarkFunctionRevisionReady>()(
            Data.TenantId,
            created.FunctionAppId,
            created.RevisionId)).RequireLifecycleSuccess();
        (await Services.GetRequiredService<PromoteFunctionRevision>()(
            Data.TenantId,
            created.FunctionAppId,
            created.RevisionId)).RequireLifecycleSuccess();
        return created;
    }

    private async Task ChangeDeploymentAsync(
        CreateFunctionAppResponse created,
        Func<ResourceDeployment, ResourceDeployment> change)
    {
        var current = await DbContext.ResourceDeployments
            .Find(item => item.Id == created.Placement.DeploymentId)
            .SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == current.Id, change(current));
    }

    private Task<FunctionApp> AppAsync(CreateFunctionAppResponse created) =>
        DbContext.FunctionApps.Find(item => item.Id == created.FunctionAppId).SingleAsync();

    private static FunctionRevisionRequest RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders", ["POST"], FunctionExposure.Internal)),
        ]);
}
