// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Infrastructure.SeaweedFSKubernetesScenario;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSBucketDataPurgerTests
{
    [Fact]
    public async Task Purge_requires_the_exact_durable_intent()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var bucket = scenario.AddBucket(new PurgingSeaweedFSLifecycle(Now, Now));
        var request = Request(bucket);
        foreach (var invalid in new[]
                 {
                     request with { TenantId = Id() }, request with { SeaweedFSId = Id() },
                     request with { BucketId = Id() }, request with { BucketName = "renamed" }
                 })
            await AssertRetryableAsync(scenario, invalid, "PurgeIntentUnavailable");

        scenario.Buckets[0] = bucket with { Lifecycle = new DeletingSeaweedFSLifecycle(Now, Now) };
        await AssertRetryableAsync(scenario, request, "PurgeIntentUnavailable");
        Assert.Empty(scenario.Api.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Purge_requires_exactly_one_placement(int placements)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var bucket = scenario.AddBucket(new PurgingSeaweedFSLifecycle(Now, Now));
        await AssertRetryableAsync(scenario, Request(bucket), "PlacementUnavailable", placements);
        Assert.Empty(scenario.Api.Requests);
    }

    [Fact]
    public async Task Purge_finishes_only_after_the_operator_confirms_data_deletion()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Finalized.Add("buckets");
        var bucket = scenario.AddBucket();
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.Reconcile();
        bucket = scenario.Buckets[0] = bucket with { Lifecycle = new PurgingSeaweedFSLifecycle(Now, Now) };

        for (var attempt = 0; attempt < 3; attempt++)
            await AssertRetryableAsync(scenario, Request(bucket), "WaitingForBucketFinalizers");
        Assert.NotEmpty(scenario.Names("s3identities"));

        scenario.CompleteFinalizers("buckets");
        PurgeSeaweedFSBucketDataOutcome outcome = default;
        for (var attempt = 0; attempt < 6 && outcome.Value is not SeaweedFSBucketDataPurged; attempt++)
            outcome = await PurgeAsync(scenario, Request(bucket), 1);
        Assert.IsType<SeaweedFSBucketDataPurged>(outcome.Value);
        Assert.Empty(scenario.Names("s3identities"));
        Assert.Empty(scenario.Names("s3credentials"));
        Assert.Equal([scenario.Name], scenario.Names("seaweeds"));
    }

    private static PurgeSeaweedFSBucketDataRequest Request(SeaweedFSBucket bucket) => new(
        bucket.TenantId,
        bucket.SeaweedFSId,
        bucket.Id,
        bucket.Name);

    private static async Task AssertRetryableAsync(
        SeaweedFSKubernetesScenario scenario,
        PurgeSeaweedFSBucketDataRequest request,
        string code,
        int placements = 1) => Assert.Equal(
        new SeaweedFSBucketPurgeRetryableFailure(code),
        (await PurgeAsync(scenario, request, placements)).Value);

    private static Task<PurgeSeaweedFSBucketDataOutcome> PurgeAsync(
        SeaweedFSKubernetesScenario scenario,
        PurgeSeaweedFSBucketDataRequest request,
        int placements)
    {
        var deployment = scenario.Deployment;
        var placement = new ResourceDeploymentRuntimePlacementDto(
            deployment.Id,
            deployment.ResourceId,
            deployment.RuntimeCellId,
            deployment.Placement.DeploymentTargetId,
            Namespace,
            1,
            deployment.DesiredGeneration,
            deployment.Placement.Compute,
            ResourceDeploymentStatus.Applied,
            ResourceDeploymentDesiredOperation.Apply,
            deployment.IsolationScopeId,
            true);
        return new SeaweedFSBucketDataPurger(
            scenario.LoadInstance,
            (
                    tenantId, instanceId,
                    bucketId, _) =>
                Task.FromResult(
                    scenario.Buckets.SingleOrDefault(bucket => bucket.TenantId == tenantId &&
                        bucket.SeaweedFSId == instanceId && bucket.Id == bucketId)),
            (_, _) => Task.FromResult<IReadOnlyList<ResourceDeploymentRuntimePlacementDto>>(
                Enumerable.Repeat(placement, placements).ToArray()),
            scenario.Clients,
            scenario.Reconciler).InvokeAsync(request, CancellationToken.None);
    }
}
