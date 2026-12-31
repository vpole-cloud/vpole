// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionResourcePlacementResolverTests
{
    [Theory]
    [InlineData(ResourceDeploymentStatus.Applied, true, true, true)]
    // The applied generation is being verified.
    [InlineData(ResourceDeploymentStatus.Pending, true, true, true)]
    [InlineData(ResourceDeploymentStatus.Reconciling, true, true, true)]
    // An update requested a new generation: only the promoted revision may use the placement.
    [InlineData(ResourceDeploymentStatus.Pending, false, false, true)]
    [InlineData(ResourceDeploymentStatus.Reconciling, false, false, true)]
    [InlineData(ResourceDeploymentStatus.Prepared, false, false, false)]
    [InlineData(ResourceDeploymentStatus.WaitingForRuntimeCell, false, false, false)]
    [InlineData(ResourceDeploymentStatus.Failed, false, false, false)]
    public async Task Deployment_state_decides_who_may_use_the_placement(
        ResourceDeploymentStatus status,
        bool servesAppliedGeneration,
        bool mayStart,
        bool mayServe)
    {
        var app = App();
        var resolver = DeploymentPlacements.Resolver(
            status,
            placement => placement with { ServesAppliedGeneration = servesAppliedGeneration });

        AssertOutcome(mayStart, await resolver.ResolveForStartAsync(app));
        AssertOutcome(mayServe, await resolver.ResolveForServingAsync(app));
        AssertOutcome(ready: true, await resolver.ResolveForStopAsync(app));
    }

    [Theory]
    [InlineData(ResourceDeploymentStatus.Failed)]
    [InlineData(ResourceDeploymentStatus.WaitingForRuntimeCell)]
    public async Task Cluster_that_does_not_answer_leaves_only_the_running_pods(ResourceDeploymentStatus status)
    {
        var app = App();
        var resolver = DeploymentPlacements.WithoutAnswer(status);

        AssertOutcome(ready: false, await resolver.ResolveForStartAsync(app));
        Assert.True(
            Assert.IsType<FunctionResourcePlacement>((await resolver.ResolveForServingAsync(app)).Value)
                .RunningPodsOnly);
        Assert.False(
            Assert.IsType<FunctionResourcePlacement>((await resolver.ResolveForStopAsync(app)).Value).RunningPodsOnly);
    }

    [Fact]
    public async Task Deployment_that_is_being_deleted_is_not_ready()
    {
        var app = App();
        var resolver = DeploymentPlacements.Resolver(
            ResourceDeploymentStatus.Pending,
            placement => placement with
            {
                DesiredOperation = ResourceDeploymentDesiredOperation.Delete, KeepsServingWithoutAnswer = true,
            });

        AssertOutcome(ready: false, await resolver.ResolveForStartAsync(app));
        AssertOutcome(ready: false, await resolver.ResolveForServingAsync(app));
        AssertOutcome(ready: false, await resolver.ResolveForStopAsync(app));
    }

    [Theory]
    [InlineData("cell")]
    [InlineData("target")]
    [InlineData("missing")]
    public async Task Deployment_of_another_placement_never_matches(string difference)
    {
        var app = App();
        var resolver = DeploymentPlacements.Resolver(
            ResourceDeploymentStatus.Applied,
            placement => difference switch
            {
                "cell" => placement with { RuntimeCellId = "507f1f77bcf86cd799439077" },
                "target" => placement with { DeploymentTargetId = "507f1f77bcf86cd799439078" },
                _ => null,
            });

        Assert.IsType<FunctionResourcePlacementMismatch>((await resolver.ResolveForStartAsync(app)).Value);
        Assert.IsType<FunctionResourcePlacementMismatch>((await resolver.ResolveForServingAsync(app)).Value);
        Assert.IsType<FunctionResourcePlacementMismatch>((await resolver.ResolveForStopAsync(app)).Value);
    }

    private static void AssertOutcome(bool ready, FunctionResourcePlacementOutcome outcome)
    {
        if (ready)
            Assert.IsType<FunctionResourcePlacement>(outcome.Value);
        else
            Assert.IsType<FunctionResourcePlacementNotReady>(outcome.Value);
    }

    private static FunctionApp App()
    {
        var spec = new FunctionRevisionSpecInput(
            new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
            PoleFunctionProtocol.Version,
            new FunctionConfiguration(
                ImmutableDictionary<string, string>.Empty,
                ImmutableDictionary<string, FunctionSecretReference>.Empty),
            new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
            new FunctionScalingPolicy(0, 4, 2, 8, 30, 30),
            [
                new FunctionHandlerSpec(
                    "webhook",
                    4,
                    new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Public)),
            ],
            InternetAccess: false);
        return FunctionAppFactory.Create(
                "tenant-1",
                "resource-group-1",
                new FunctionPlacementIdentity(
                    "507f1f77bcf86cd799439091",
                    "507f1f77bcf86cd799439092",
                    "507f1f77bcf86cd799439093"),
                "order-functions",
                "orders",
                spec,
                [],
                DateTimeOffset.UnixEpoch)
            .FunctionApp;
    }
}

/// <summary>The real placement resolver over a deployment in a chosen state.</summary>
internal static class DeploymentPlacements
{
    /// <summary>A profile that asks for nothing special.</summary>
    public static ResourceDeploymentComputeConfiguration Compute { get; } = new(
        "507f1f77bcf86cd799439019",
        "507f1f77bcf86cd799439093",
        "General purpose",
        new ResourceDeploymentComputeResourceValues(100, 128),
        new ResourceDeploymentComputeResourceValues(500, 512),
        ComputeArchitecture.Any,
        [],
        [],
        [],
        [],
        [],
        RuntimeClassName: null);

    /// <summary>The checks of the deployment only got no answer from the cluster.</summary>
    public static FunctionResourcePlacementResolver WithoutAnswer(
        ResourceDeploymentStatus status = ResourceDeploymentStatus.Failed) => Resolver(
        status,
        placement => placement with { KeepsServingWithoutAnswer = true });

    public static FunctionResourcePlacementResolver Resolver(
        ResourceDeploymentStatus status,
        Func<ResourceDeploymentRuntimePlacementDto, ResourceDeploymentRuntimePlacementDto?>? change = null) =>
        new((request, _) =>
        {
            var placement = new ResourceDeploymentRuntimePlacementDto(
                request.DeploymentId,
                request.ResourceId,
                "507f1f77bcf86cd799439092",
                "507f1f77bcf86cd799439093",
                "pole-tenant-rg",
                DeploymentRevision: 1,
                DesiredGeneration: 1,
                Compute,
                status,
                ResourceDeploymentDesiredOperation.Apply,
                "507f1f77bcf86cd799439044",
                ServesAppliedGeneration: status == ResourceDeploymentStatus.Applied);
            return Task.FromResult(change is null ? placement : change(placement));
        });
}
