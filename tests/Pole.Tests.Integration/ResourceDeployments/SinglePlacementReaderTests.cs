// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Database;
using Pole.Features.ResourceDeployments.Application.Planning;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

[Collection(IntegrationTestCollection.Global)]
public sealed class SinglePlacementReaderTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private static readonly ResourceDeploymentPlanningRequest Request = new(
        ObjectId.GenerateNewId().ToString(),
        ResourceTypeId.Create("pole/redis"),
        ObjectId.GenerateNewId().ToString());

    [Theory]
    [InlineData(ResourceDeploymentPlanningState.Prepared, true)]
    [InlineData(ResourceDeploymentPlanningState.Active, true)]
    [InlineData(ResourceDeploymentPlanningState.Deleting, false)]
    public async Task The_only_placement_is_returned_until_its_deletion(
        ResourceDeploymentPlanningState state,
        bool expected)
    {
        var placement = Placement(state);

        Assert.Same(expected ? placement : null, await LoadAsync(Snapshot(placement)));
    }

    [Fact]
    public async Task No_placement_or_several_give_nothing()
    {
        Assert.Null(await LoadAsync(new ResourceDeploymentPlanningUnavailable()));
        Assert.Null(await LoadAsync(Snapshot()));
        Assert.Null(
            await LoadAsync(
                Snapshot(
                    Placement(ResourceDeploymentPlanningState.Active),
                    Placement(ResourceDeploymentPlanningState.Active))));
    }

    private Task<ResourceDeploymentPlanningItem?> LoadAsync(LoadResourceDeploymentPlanningSnapshotOutcome stored) =>
        new SinglePlacementReader(
            (
                request, session,
                _) =>
            {
                Assert.Same(Request, request);
                Assert.True(session.IsInTransaction);
                return Task.FromResult(stored);
            },
            new CommandTransactions(new MongoRunTransaction(Database.Client))).LoadAsync(Request, default);

    private static ResourceDeploymentPlanningSnapshot Snapshot(params ResourceDeploymentPlanningItem[] items) => new(
        Request.TenantId,
        Request.ResourceType,
        Request.ResourceId,
        items);

    private static ResourceDeploymentPlanningItem Placement(ResourceDeploymentPlanningState state)
    {
        var targetId = ObjectId.GenerateNewId().ToString();
        return new ResourceDeploymentPlanningItem(
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            targetId,
            Revision: 1,
            FixedReplicas: 1,
            ResourceDeploymentTestData.ContractCompute(targetId),
            state,
            Storage: null,
            Ingress: null,
            DeploymentTargetConfigurationRevision: 1,
            DesiredGeneration: 1,
            ResourceRevision: 1);
    }
}
