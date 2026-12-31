// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Agent;
using Pole.Features.Functions.Runtime.Coordination;
using Pole.Features.Functions.Runtime.Endpoints;
using Pole.Features.Functions.Runtime.Gateway;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Scaling;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed partial class FunctionScalerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-17T12:00:00Z");

    [Theory]
    [InlineData(5, 3)]
    [InlineData(100, 4)]
    public async Task Pending_demand_scales_up_immediately_using_ceiling_and_maximum_clamp(
        int pending,
        int expectedReplicas)
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 4, 2, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.AdmissionRequests = pending;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([expectedReplicas], harness.Kubernetes.ScaleRequests);
    }

    [Theory]
    [InlineData(ResourceDeploymentStatus.Pending, true)]
    [InlineData(ResourceDeploymentStatus.Reconciling, true)]
    [InlineData(ResourceDeploymentStatus.Failed, false)]
    public async Task Demand_scales_up_while_the_deployment_reconciles_but_not_after_it_failed(
        ResourceDeploymentStatus status,
        bool scales)
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 4, 2, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0),
            placementResolver: DeploymentPlacements.Resolver(status));
        harness.Coordinator.AdmissionRequests = 2;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal(scales ? [1] : [], harness.Kubernetes.ScaleRequests);
    }

    [Theory]
    // Demand without a pod, demand for more pods, fewer pods than the minimum, and idle pods.
    [InlineData(0, 0, 5)]
    [InlineData(0, 1, 5)]
    [InlineData(2, 1, 0)]
    [InlineData(0, 3, 0)]
    public async Task Cluster_that_does_not_answer_changes_no_instances(
        int minInstances,
        int pods,
        int pending)
    {
        Assert.NotEmpty(await ScaleAsync(placementResolver: null));
        Assert.Empty(await ScaleAsync(DeploymentPlacements.WithoutAnswer()));

        // Without the first call the test could pass because nothing had to change for this reason.
        async Task<IReadOnlyList<int>> ScaleAsync(IFunctionResourcePlacementResolver? placementResolver)
        {
            var harness = CreateHarness(
                scaling: new FunctionScalingPolicy(minInstances, 4, 2, 8, 30, 30),
                replicaState: new FunctionReplicaState(pods, pods, pods, pods),
                endpoints: [.. Enumerable.Range(1, pods).Select(pod => Endpoint($"pod-{pod}"))],
                placementResolver: placementResolver);
            harness.Agent.StatusFactory = endpoint => ValidStatus(endpoint);
            harness.Coordinator.AdmissionRequests = pending;
            await harness.Scaler.RunOnceAsync(CancellationToken.None);
            harness.Time.Advance(TimeSpan.FromMinutes(1));
            await harness.Scaler.RunOnceAsync(CancellationToken.None);
            return harness.Kubernetes.ScaleRequests;
        }
    }

    [Fact]
    public async Task Durable_timer_demand_activates_zero_scaled_revision()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0),
            durableDemand: new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["webhook"] = 3,
            });

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([1], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Handler_concurrency_limit_can_require_more_instances_than_app_target()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 8, 8, 30, 30),
            handlerConcurrency: 2,
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Agent.StatusFactory = endpoint => ValidStatus(
            endpoint,
            appReserved: 4,
            handlerReserved: 4,
            handlerLimit: 4);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([2], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Pending_handler_demand_uses_handler_concurrency_limit()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 10, 10, 30, 30),
            handlerConcurrency: 1,
            replicaState: new FunctionReplicaState(2, 2, 2, 2),
            endpoints: [Endpoint("pod-1"), Endpoint("pod-2")]);
        harness.Agent.StatusFactory = endpoint => ValidStatus(
            endpoint,
            appReserved: 1,
            handlerReserved: 1,
            handlerLimit: 1);
        harness.Coordinator.AdmissionRequests = 1;
        harness.Coordinator.HandlerRequests = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["webhook"] = 1,
        };

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([3], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Busy_revision_is_not_partially_scaled_down()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(4, 4, 4, 4),
            endpoints:
            [
                Endpoint("pod-1"),
                Endpoint("pod-2"),
                Endpoint("pod-3"),
                Endpoint("pod-4"),
            ]);
        harness.Agent.StatusFactory = endpoint => ValidStatus(
            endpoint,
            appReserved: endpoint.TargetUid == "pod-1" ? 1 : 0);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incomplete_or_invalid_agent_sample_blocks_scale_down(bool invalidSample)
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Agent.StatusFactory = endpoint => invalidSample
            ? ValidStatus(endpoint) with { AgentInstanceId = "another-pod" }
            : null;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Endpoint_and_deployment_replica_mismatch_blocks_scale_down()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(2, 2, 2, 2),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Serving_revision_scales_to_zero_only_after_idle_delay()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 20, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(9));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(9));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);

        harness.Time.Advance(TimeSpan.FromSeconds(2));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Expired_ownership_reacquisition_in_same_incarnation_preserves_idle_timing()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 20, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(11));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(11));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal(3, harness.Coordinator.OwnershipRequests.Count);
        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Scale_down_is_retried_when_deployment_returns_to_old_converged_size()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Kubernetes.ReplicaState = new FunctionReplicaState(0, 0, 0);
        harness.Endpoints.Endpoints = [];
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Kubernetes.ReplicaState = new FunctionReplicaState(1, 1, 1, 1);
        harness.Endpoints.Endpoints = [Endpoint("pod-1")];
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0, 0], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Request_arriving_before_scale_down_barrier_blocks_final_scale_decision()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Coordinator.BeginningQuiescing = () => harness.Coordinator.AdmissionRequests = 1;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
        Assert.False(harness.Coordinator.Quiescing);
    }

    [Fact]
    public async Task Invocation_started_before_barrier_is_seen_by_guarded_agent_resample()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        var observations = 0;
        harness.Agent.StatusFactory = endpoint => ValidStatus(
            endpoint,
            appReserved: Interlocked.Increment(ref observations) == 1 ? 0 : 1);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
        Assert.False(harness.Coordinator.Quiescing);
    }

    [Fact]
    public async Task Scale_down_barrier_is_held_until_deployment_converges()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.True(harness.Coordinator.Quiescing);
        harness.Kubernetes.ReplicaState = new FunctionReplicaState(0, 0, 0);
        harness.Endpoints.Endpoints = [];
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.False(harness.Coordinator.Quiescing);
    }

    [Fact]
    public async Task Draining_revision_is_retired_only_after_scale_to_zero_converges()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 10, 30),
            status: new DrainingFunctionRevisionStatus(Now, DrainingSinceUtc: Now),
            isServing: false,
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(9));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
        Assert.Empty(harness.TargetSource.Retired);

        harness.Kubernetes.ReplicaState = new FunctionReplicaState(0, 0, 0);
        harness.Endpoints.Endpoints = [];
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Single(harness.TargetSource.Retired);
        Assert.Equal(harness.Target.Revision.Id, harness.TargetSource.Retired[0].Revision.Id);
    }

    [Theory]
    [InlineData("the only pod is silent")]
    [InlineData("one of three pods is silent")]
    [InlineData("a pod answers now and then")]
    [InlineData("a pod always reports work")]
    [InlineData("one pod is not ready")]
    [InlineData("no pod is ready")]
    [InlineData("idle, with a long scale-down delay")]
    [InlineData("the deployment failed")]
    [InlineData("the cluster did not answer")]
    public async Task Replaced_revision_stops_at_the_drain_limit_and_not_before(string state)
    {
        var harness = CreateDrainingHarness(state);

        // 30 s upload, 30 s activation, 120 s execution and 30 s reserve.
        harness.Time.Advance(TimeSpan.FromSeconds(209));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        Assert.Empty(harness.Kubernetes.ScaleRequests);

        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
        Assert.True(harness.Coordinator.Quiescing);
        Assert.Equal(harness.Coordinator.Generation, Assert.Single(harness.Kubernetes.ScaleGenerations));

        harness.Kubernetes.ReplicaState = harness.Kubernetes.ReplicaState with
        {
            Current = 0, Ready = 0, Available = 0, GenerationObserved = true,
        };
        harness.Endpoints.Endpoints = [];
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        Assert.Single(harness.TargetSource.Retired);
    }

    [Fact]
    public async Task New_scaler_does_not_start_the_drain_limit_again()
    {
        var first = CreateDrainingHarness("the only pod is silent");
        first.Time.Advance(TimeSpan.FromSeconds(200));
        await first.Scaler.RunOnceAsync(CancellationToken.None);

        var second = CreateDrainingHarness("the only pod is silent");
        second.Time.Advance(TimeSpan.FromSeconds(210));
        await second.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(first.Kubernetes.ScaleRequests);
        Assert.Equal([0], second.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Revision_replaced_before_the_moment_was_stored_has_reached_the_drain_limit()
    {
        var harness = CreateDrainingHarness(
            "the only pod is silent",
            new DrainingFunctionRevisionStatus(Now, DrainingSinceUtc: null));

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Work_that_Pole_knows_keeps_a_replaced_revision_after_the_drain_limit(bool timerRun)
    {
        var harness = CreateDrainingHarness("the only pod is silent", timerRuns: timerRun ? 1 : 0);
        harness.Coordinator.AdmissionRequests = timerRun ? 0 : 1;
        harness.Time.Advance(TimeSpan.FromHours(1));

        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        Assert.Empty(harness.Kubernetes.ScaleRequests);

        harness.Coordinator.AdmissionRequests = 0;
        harness.TargetSource.Targets =
        [
            harness.Target with { DurableDemandByHandler = new Dictionary<string, int>(StringComparer.Ordinal) },
        ];
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Timer_run_that_appears_behind_the_barrier_aborts_the_stop_after_the_drain_limit()
    {
        var harness = CreateDrainingHarness("the only pod is silent");
        harness.Time.Advance(TimeSpan.FromHours(1));
        harness.Coordinator.BeginningQuiescing = () => harness.TargetSource.Targets =
        [
            harness.Target with { DurableDemandByHandler = new Dictionary<string, int> { ["webhook"] = 1 } },
        ];

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
        Assert.Equal([FunctionQuiescingCompletionOutcome.Aborted], harness.Coordinator.QuiescingCompletions);
    }

    [Fact]
    public async Task Failed_deployment_starts_no_pods_for_a_timer_run_of_a_replaced_revision()
    {
        var harness = CreateDrainingHarness("the deployment failed", timerRuns: 20);
        harness.Time.Advance(TimeSpan.FromHours(1));

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Silent_serving_revision_is_never_stopped_by_the_drain_limit()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Agent.StatusFactory = _ => null;

        harness.Time.Advance(TimeSpan.FromDays(2));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Serving_revision_restores_minimum_instances_without_waiting_for_idle_evidence()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(2, 5, 4, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([2], harness.Kubernetes.ScaleRequests);
    }

    [Theory]
    [InlineData(1, new[] { 3 })]
    // The start has already asked for the minimum, and Kubernetes is still starting the other pods.
    [InlineData(3, new int[0])]
    public async Task Revision_that_became_active_with_one_ready_pod_reaches_its_minimum(int requested, int[] expected)
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(3, 5, 4, 8, 30, 30),
            replicaState: new FunctionReplicaState(requested, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal(expected, harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Scale_change_uses_coordinator_intent_observed_replicas_and_fenced_generation()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.AdmissionRequests = 3;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        var begin = Assert.Single(harness.Coordinator.ScaleRequests);
        Assert.Equal(0, begin.ObservedReplicas);
        Assert.Null(begin.QuiescingEpoch);
        Assert.Equal([1], harness.Kubernetes.ScaleRequests);
        var generation = Assert.Single(harness.Kubernetes.ScaleGenerations);
        var completion = Assert.Single(harness.Coordinator.ScaleCompletions);
        Assert.Equal(generation, completion.Generation);
        Assert.Equal(FunctionCoordinationCompletionOutcome.Applied, completion.Outcome);
        Assert.Equal(begin.ScalerToken, completion.ScalerToken);
    }

    [Fact]
    public async Task Observed_replicas_classify_first_coordinated_change_as_scale_down()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Coordinator.DesiredReplicas = null;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
        var begin = Assert.Single(harness.Coordinator.ScaleRequests);
        Assert.Equal(1, begin.ObservedReplicas);
        Assert.NotNull(begin.QuiescingEpoch);
    }

    [Fact]
    public async Task Coordinator_failure_prevents_kubernetes_change()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 2, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.AdmissionRequests = 4;
        harness.Coordinator.ThrowOnSnapshot = true;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Coordinator.ScaleRequests);
        Assert.Empty(harness.Kubernetes.ScaleRequests);
    }

    [Fact]
    public async Task Ownership_is_renewed_and_incarnation_change_resets_idle_timing()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 20, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(9));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Coordinator.RestartIncarnation("coordinator-2");
        harness.Time.Advance(TimeSpan.FromSeconds(9));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);
        harness.Time.Advance(TimeSpan.FromSeconds(2));
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Empty(harness.Kubernetes.ScaleRequests);
        Assert.NotEmpty(harness.Coordinator.RenewalRequests);
        Assert.Equal(2, harness.Coordinator.OwnershipRequests.Count);
        Assert.Single(harness.Coordinator.OwnershipRequests.Select(request => request.OwnerId).Distinct());
        Assert.Single(harness.Coordinator.OwnershipRequests.Select(request => request.OperationId).Distinct());
    }

    [Fact]
    public async Task Kubernetes_validation_failure_aborts_scale_intent_and_quiescing_barrier()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Kubernetes.ScaleResult = new FunctionRevisionKubernetesOperationError(
            new FunctionRevisionKubernetesOperationInvalid("Invalid replicas."));

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
        Assert.False(harness.Coordinator.Quiescing);
        Assert.Null(harness.Coordinator.PendingScaleIntent);
        Assert.Contains(
            harness.Coordinator.ScaleCompletions,
            completion => completion.Outcome == FunctionCoordinationCompletionOutcome.Failed);
        Assert.Equal([FunctionQuiescingCompletionOutcome.Aborted], harness.Coordinator.QuiescingCompletions);
    }

    [Fact]
    public async Task Kubernetes_uncertain_failure_keeps_scale_intent_and_quiescing_for_recovery()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 0, 30),
            replicaState: new FunctionReplicaState(1, 1, 1, 1),
            endpoints: [Endpoint("pod-1")]);
        harness.Kubernetes.ScaleResult = new FunctionRevisionKubernetesOperationError(
            new FunctionRevisionKubernetesUnavailable("Unable to scale."));

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
        Assert.True(harness.Coordinator.Quiescing);
        Assert.NotNull(harness.Coordinator.PendingScaleIntent);
        Assert.Empty(harness.Coordinator.ScaleCompletions);
        Assert.Empty(harness.Coordinator.QuiescingCompletions);

        harness.Coordinator.AdmissionRequests = 1;
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([0], harness.Kubernetes.ScaleRequests);
        Assert.True(harness.Coordinator.Quiescing);
        Assert.NotNull(harness.Coordinator.PendingScaleIntent);
        Assert.Empty(harness.Coordinator.ScaleCompletions);
        Assert.Empty(harness.Coordinator.QuiescingCompletions);
    }

    [Fact]
    public async Task Kubernetes_uncertain_failure_completes_applied_when_fenced_state_matches()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.AdmissionRequests = 1;
        harness.Kubernetes.ScaleResult = new FunctionRevisionKubernetesOperationError(
            new FunctionRevisionKubernetesUnavailable("Unable to scale."));
        harness.Kubernetes.ApplyScaleBeforeFailure = true;

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        var completion = Assert.Single(harness.Coordinator.ScaleCompletions);
        Assert.Equal(FunctionCoordinationCompletionOutcome.Applied, completion.Outcome);
        Assert.Null(harness.Coordinator.PendingScaleIntent);
        Assert.Equal(completion.Generation, harness.Kubernetes.ReplicaState.CoordinationGeneration);
        Assert.Equal(1, harness.Kubernetes.ReplicaState.Desired);
    }

    [Fact]
    public async Task Persisted_pending_scale_is_recovered_with_its_original_generation()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.SeedPendingScale(desiredReplicas: 2);
        var pending = Assert.IsType<FunctionScaleIntent>(harness.Coordinator.PendingScaleIntent);

        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([2], harness.Kubernetes.ScaleRequests);
        Assert.Equal([pending.Generation], harness.Kubernetes.ScaleGenerations);
        Assert.Null(harness.Coordinator.PendingScaleIntent);
        Assert.Contains(
            harness.Coordinator.ScaleCompletions,
            completion => completion.IntentId == pending.IntentId &&
                completion.Outcome == FunctionCoordinationCompletionOutcome.Applied);
    }

    [Theory]
    [InlineData("tenant-1", "507f1f77bcf86cd799439094")]
    [InlineData("tenant-2", "507f1f77bcf86cd799439093")]
    public async Task Stalled_revisions_do_not_keep_another_target_or_tenant_waiting(
        string stalledTenantId,
        string stalledTargetId)
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 4, 2, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.AdmissionRequests = 2;
        // Many revisions, because the order of new items is random.
        harness.TargetSource.Targets =
        [
            .. Enumerable.Range(0, 20)
                .Select(index => Another(harness.Target, index, stalledTenantId, stalledTargetId)),
            harness.Target,
        ];
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Kubernetes.Reading = revision =>
            revision.Revision.Id == harness.Target.Revision.Id ? Task.CompletedTask : release.Task;
        harness.Kubernetes.Scaled = scaled.SetResult;

        var pass = harness.Scaler.RunOnceAsync(CancellationToken.None);

        await scaled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pass.IsCompleted);
        harness.Kubernetes.Scaled = () => { };
        harness.Coordinator.AdmissionRequests = 0;
        release.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Turn_that_ends_between_the_scale_intent_and_the_write_is_continued_by_the_next_pass()
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(0, 4, 2, 8, 30, 30),
            replicaState: new FunctionReplicaState(0, 0, 0));
        harness.Coordinator.AdmissionRequests = 2;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Kubernetes.Scaling = async token =>
        {
            var stuck = Task.Delay(Timeout.InfiniteTimeSpan, token);
            writing.SetResult();
            await stuck;
        };

        var pass = harness.Scaler.RunOnceAsync(CancellationToken.None);
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Time.Advance(KubernetesTargetPass<FunctionScaler>.ItemLimit);
        await pass.WaitAsync(TimeSpan.FromSeconds(10));

        var intent = Assert.IsType<FunctionScaleIntent>(harness.Coordinator.PendingScaleIntent);
        Assert.Empty(harness.Kubernetes.ScaleRequests);
        Assert.Empty(harness.Coordinator.ScaleCompletions);

        harness.Kubernetes.Scaling = _ => Task.CompletedTask;
        await harness.Scaler.RunOnceAsync(CancellationToken.None);

        Assert.Equal([1], harness.Kubernetes.ScaleRequests);
        Assert.Equal([intent.Generation], harness.Kubernetes.ScaleGenerations);
        Assert.Equal(
            (intent.IntentId, FunctionCoordinationCompletionOutcome.Applied),
            Assert.Single(harness.Coordinator.ScaleCompletions.Select(done => (done.IntentId, done.Outcome))));
        Assert.Null(harness.Coordinator.PendingScaleIntent);
    }

    private static FunctionScaleTarget Another(
        FunctionScaleTarget target,
        int index,
        string tenantId,
        string deploymentTargetId) => target with
    {
        App = target.App with
        {
            TenantId = tenantId,
            Placement = target.App.Placement with { DeploymentTargetId = deploymentTargetId },
        },
        Revision = target.Revision with { Id = index.ToString("x24"), TenantId = tenantId },
    };

    private static Harness CreateDrainingHarness(
        string state,
        DrainingFunctionRevisionStatus? status = null,
        int timerRuns = 0)
    {
        var harness = CreateHarness(
            scaling: new FunctionScalingPolicy(
                1,
                5,
                4,
                8,
                state.StartsWith("idle", StringComparison.Ordinal) ? 3600 : 0,
                30),
            status: status ?? new DrainingFunctionRevisionStatus(Now.AddDays(-1), DrainingSinceUtc: Now),
            isServing: false,
            replicaState: state switch
            {
                "one of three pods is silent" => new FunctionReplicaState(3, 3, 3, 3),
                "one pod is not ready" => new FunctionReplicaState(2, 2, 1, 1),
                "no pod is ready" => new FunctionReplicaState(1, 1, 0, 0),
                _ => new FunctionReplicaState(1, 1, 1, 1),
            },
            endpoints: state switch
            {
                "one of three pods is silent" => [Endpoint("pod-1"), Endpoint("pod-2"), Endpoint("pod-3")],
                "no pod is ready" => [],
                _ => [Endpoint("pod-1")],
            },
            durableDemand: timerRuns == 0 ? null : new Dictionary<string, int> { ["webhook"] = timerRuns },
            placementResolver: state switch
            {
                "the deployment failed" => DeploymentPlacements.Resolver(ResourceDeploymentStatus.Failed),
                "the cluster did not answer" => DeploymentPlacements.WithoutAnswer(),
                _ => null,
            });
        var answers = 0;
        harness.Agent.StatusFactory = endpoint => state switch
        {
            "the only pod is silent" => null,
            "one of three pods is silent" => endpoint.TargetUid == "pod-3" ? null : ValidStatus(endpoint),
            "a pod answers now and then" => answers++ % 2 == 0 ? ValidStatus(endpoint) : null,
            "a pod always reports work" => ValidStatus(endpoint, appReserved: 1),
            _ => ValidStatus(endpoint),
        };
        return harness;
    }

    private static Harness CreateHarness(
        FunctionScalingPolicy scaling,
        FunctionReplicaState replicaState,
        int handlerConcurrency = 8,
        FunctionRevisionStatus? status = null,
        bool isServing = true,
        IReadOnlyList<FunctionEndpoint>? endpoints = null,
        IReadOnlyDictionary<string, int>? durableDemand = null,
        IFunctionResourcePlacementResolver? placementResolver = null,
        MutableTimeProvider? time = null,
        IFunctionScalingCoordinator? realCoordinator = null)
    {
        var target = CreateTarget(scaling, handlerConcurrency, status, isServing, durableDemand);
        var targetSource = new FakeTargetSource(target);
        var endpointRegistry = new FakeEndpointRegistry
        {
            Endpoints = endpoints?.ToImmutableArray() ?? [],
        };
        time ??= new MutableTimeProvider(Now);
        var agent = new FakeAgentClient();
        var coordinator = new FakeScalingCoordinator(time)
        {
            DesiredReplicas = replicaState.Desired,
        };
        var kubernetes = new FakeKubernetesManager { ReplicaState = replicaState };
        var scaler = new FunctionScaler(
            targetSource,
            endpointRegistry,
            agent,
            realCoordinator ?? coordinator,
            placementResolver ?? new FixedPlacementResolver(),
            kubernetes,
            new FunctionScalerOptions { AgentStatusTimeoutSeconds = 1 },
            new FunctionGatewayOptions(),
            time,
            NullLogger<FunctionScaler>.Instance);
        return new Harness(target, targetSource, endpointRegistry, agent, coordinator, kubernetes, time, scaler);
    }

    private static FunctionScaleTarget CreateTarget(
        FunctionScalingPolicy scaling,
        int handlerConcurrency,
        FunctionRevisionStatus? status,
        bool isServing,
        IReadOnlyDictionary<string, int>? durableDemand)
    {
        var spec = new FunctionRevisionSpecInput(
            new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
            PoleFunctionProtocol.Version,
            new FunctionConfiguration(
                ImmutableDictionary<string, string>.Empty,
                ImmutableDictionary<string, FunctionSecretReference>.Empty),
            new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
            scaling,
            [
                new FunctionHandlerSpec(
                    "webhook",
                    handlerConcurrency,
                    new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Public)),
            ],
            InternetAccess: false);
        var created = FunctionAppFactory.Create(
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
            Now);
        var revision = created.Revision with
        {
            Id = "507f1f77bcf86cd799439012",
            FunctionAppId = "507f1f77bcf86cd799439011",
            Status = status ?? new ActiveFunctionRevisionStatus(Now),
        };
        var app = created.FunctionApp with
        {
            Id = revision.FunctionAppId,
            ActiveRevisionId = isServing ? revision.Id : null,
            PendingRevisionId = null,
            Status = FunctionAppStatus.Ready,
        };
        return new FunctionScaleTarget(
            app,
            revision,
            isServing,
            durableDemand ?? new Dictionary<string, int>(StringComparer.Ordinal));
    }

    private static FunctionEndpoint Endpoint(string podUid) => new($"10.0.0.{podUid[^1]}", 8080, podUid);

    private static FunctionAgentStatusResponse ValidStatus(
        FunctionEndpoint endpoint,
        int appReserved = 0,
        int handlerReserved = 0,
        int handlerLimit = 8) => new(
        PoleFunctionProtocol.Version,
        endpoint.TargetUid!,
        FunctionAgentLifecycleState.Accepting,
        new FunctionCapacityStatus(8, appReserved, 0, 8 - appReserved),
        [
            new FunctionHandlerCapacityStatus(
                "webhook",
                new FunctionCapacityStatus(handlerLimit, handlerReserved, 0, handlerLimit - handlerReserved)),
        ],
        [],
        false,
        Now);

    private sealed record Harness(
        FunctionScaleTarget Target,
        FakeTargetSource TargetSource,
        FakeEndpointRegistry Endpoints,
        FakeAgentClient Agent,
        FakeScalingCoordinator Coordinator,
        FakeKubernetesManager Kubernetes,
        MutableTimeProvider Time,
        FunctionScaler Scaler
    );

    private sealed class FakeTargetSource(
        FunctionScaleTarget target
    ) : IFunctionScaleTargetSource
    {
        public IReadOnlyList<FunctionScaleTarget> Targets { get; set; } = [target];
        public List<FunctionScaleTarget> Retired { get; } = [];

        public Task<IReadOnlyList<FunctionScaleTarget>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Targets);

        public Task<FunctionRevisionLifecycleOutcome> MarkRetiredAsync(
            FunctionScaleTarget retired,
            CancellationToken cancellationToken)
        {
            Retired.Add(retired);
            return Task.FromResult<FunctionRevisionLifecycleOutcome>(new FunctionRevisionLifecycleCompleted());
        }
    }

    private sealed class FakeEndpointRegistry : IFunctionEndpointRegistry
    {
        public ImmutableArray<FunctionEndpoint> Endpoints { get; set; } = [];

        public FunctionEndpointSnapshot GetSnapshot(FunctionServiceKey service) => new(service, Endpoints, Now);

        public void ReplaceTarget(string deploymentTargetId, IEnumerable<V1EndpointSlice> slices) =>
            throw new NotSupportedException();

        public void ApplySlice(string deploymentTargetId, V1EndpointSlice slice) => throw new NotSupportedException();

        public void DeleteSlice(
            string deploymentTargetId,
            string @namespace,
            string sliceName) => throw new NotSupportedException();

        public void RemoveTarget(string deploymentTargetId) => throw new NotSupportedException();
    }

    private sealed class FixedPlacementResolver : IFunctionResourcePlacementResolver
    {
        public Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => Task.FromResult<FunctionResourcePlacementOutcome>(
            new FunctionResourcePlacement(
                app.Placement.ResourceDeploymentId,
                app.Placement.RuntimeCellId,
                app.Placement.DeploymentTargetId,
                "pole-tenant-rg",
                "507f1f77bcf86cd799439044",
                DeploymentPlacements.Compute));
    }

    private sealed class FakeScalingCoordinator(
        MutableTimeProvider time
    ) : IFunctionScalingCoordinator
    {
        private readonly ConcurrentDictionary<FunctionRevisionCoordinationKey, FunctionScalerOwnershipToken> ownerships
            = new();

        private int intentSequence;
        private int ownershipSequence;

        public string Incarnation { get; set; } = "coordinator-1";
        public long Generation { get; set; } = 10;
        public int? DesiredReplicas { get; set; }
        public int AdmissionRequests { get; set; }

        public IReadOnlyDictionary<string, int> HandlerRequests { get; set; }
            = new Dictionary<string, int>(StringComparer.Ordinal);

        public FunctionQuiescingIntent? QuiescingIntent { get; private set; }
        public FunctionScaleIntent? PendingScaleIntent { get; private set; }
        public bool Quiescing => QuiescingIntent is not null;
        public bool RejectOwnership { get; set; }
        public bool RejectRenewal { get; set; }
        public bool ThrowOnSnapshot { get; set; }
        public bool ThrowOnBeginScale { get; set; }
        public Action? BeginningQuiescing { get; set; }
        public List<FunctionScalerOwnershipRequest> OwnershipRequests { get; } = [];
        public List<FunctionScalerOwnershipToken> RenewalRequests { get; } = [];
        public List<FunctionScaleBeginRequest> ScaleRequests { get; } = [];
        public List<FunctionScaleCompleteRequest> ScaleCompletions { get; } = [];
        public List<FunctionQuiescingCompletionOutcome> QuiescingCompletions { get; } = [];

        public Task<FunctionScalerOwnershipDecision> TryAcquireOwnershipAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScalerOwnershipRequest request,
            CancellationToken cancellationToken = default)
        {
            OwnershipRequests.Add(request);
            var ownership = ownerships.GetValueOrDefault(key);
            if (RejectOwnership)
                return Task.FromResult(
                    new FunctionScalerOwnershipDecision(FunctionScalerOwnershipDecisionKind.Busy, null, 1));

            if (ownership is not null && ownership.ExpiresAtUtc > time.GetUtcNow() &&
                (!string.Equals(ownership.OperationId, request.OperationId, StringComparison.Ordinal) || !string.Equals(
                    ownership.OwnerId,
                    request.OwnerId,
                    StringComparison.Ordinal)))
                return Task.FromResult(
                    new FunctionScalerOwnershipDecision(FunctionScalerOwnershipDecisionKind.Busy, null, 1));

            ownership = ownership is not null && ownership.ExpiresAtUtc > time.GetUtcNow() &&
                string.Equals(ownership.OperationId, request.OperationId, StringComparison.Ordinal) &&
                string.Equals(ownership.OwnerId, request.OwnerId, StringComparison.Ordinal)
                    ? ownership
                    : new FunctionScalerOwnershipToken(
                        request.OperationId,
                        request.OwnerId,
                        $"ownership-{++ownershipSequence}",
                        Incarnation,
                        time.GetUtcNow().AddSeconds(10));
            ownerships[key] = ownership;
            return Task.FromResult(
                new FunctionScalerOwnershipDecision(FunctionScalerOwnershipDecisionKind.Granted, ownership, 0));
        }

        public Task<FunctionScalerOwnershipDecision> RenewOwnershipAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScalerOwnershipToken token,
            CancellationToken cancellationToken = default)
        {
            RenewalRequests.Add(token);
            if (RejectRenewal || !Owns(key, token))
                return Task.FromResult(
                    new FunctionScalerOwnershipDecision(FunctionScalerOwnershipDecisionKind.Rejected, null, 0));

            var ownership = ownerships[key] = token with { ExpiresAtUtc = time.GetUtcNow().AddSeconds(10) };
            return Task.FromResult(
                new FunctionScalerOwnershipDecision(FunctionScalerOwnershipDecisionKind.Granted, ownership, 0));
        }

        public Task<FunctionScalerOwnershipReleaseDecision> ReleaseOwnershipAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScalerOwnershipToken token,
            CancellationToken cancellationToken = default)
        {
            if (!Owns(key, token))
                return Task.FromResult(FunctionScalerOwnershipReleaseDecision.Stale);
            ownerships.TryRemove(key, out _);
            return Task.FromResult(FunctionScalerOwnershipReleaseDecision.Released);
        }

        public Task<FunctionQuiescingDecision> BeginQuiescingAsync(
            FunctionRevisionCoordinationKey key,
            FunctionQuiescingBeginRequest request,
            CancellationToken cancellationToken = default)
        {
            BeginningQuiescing?.Invoke();
            if (!Owns(key, request.ScalerToken))
                return Task.FromResult(new FunctionQuiescingDecision(FunctionQuiescingDecisionKind.Stale, null, 0));
            if (AdmissionRequests != 0)
                return Task.FromResult(
                    new FunctionQuiescingDecision(FunctionQuiescingDecisionKind.ActiveAdmissions, null, 1));
            if (QuiescingIntent is not null && !string.Equals(
                    QuiescingIntent.OperationId,
                    request.OperationId,
                    StringComparison.Ordinal))
                return Task.FromResult(new FunctionQuiescingDecision(FunctionQuiescingDecisionKind.Busy, null, 1));

            QuiescingIntent ??= new FunctionQuiescingIntent(
                request.OperationId,
                $"quiescing-{++intentSequence}",
                ++Generation,
                time.GetUtcNow(),
                time.GetUtcNow().AddMinutes(5),
                request.IsServing);
            return Task.FromResult(
                new FunctionQuiescingDecision(
                    FunctionQuiescingDecisionKind.Granted,
                    new FunctionQuiescingLease(
                        QuiescingIntent.OperationId,
                        QuiescingIntent.LeaseId,
                        QuiescingIntent.Epoch,
                        QuiescingIntent.ExpiresAtUtc),
                    0));
        }

        public Task<FunctionQuiescingCompleteDecision> CompleteQuiescingAsync(
            FunctionRevisionCoordinationKey key,
            FunctionQuiescingCompleteRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!Owns(key, request.ScalerToken) || QuiescingIntent is null ||
                QuiescingIntent.LeaseId != request.LeaseId || QuiescingIntent.Epoch != request.Epoch)
                return Task.FromResult(FunctionQuiescingCompleteDecision.Stale);
            if (PendingScaleIntent is not null)
                return Task.FromResult(FunctionQuiescingCompleteDecision.Busy);
            if (AdmissionRequests != 0)
                return Task.FromResult(FunctionQuiescingCompleteDecision.ActiveAdmissions);

            QuiescingCompletions.Add(request.Outcome);
            QuiescingIntent = null;
            if (request.Outcome == FunctionQuiescingCompletionOutcome.Aborted)
                Generation++;
            return Task.FromResult(FunctionQuiescingCompleteDecision.Completed);
        }

        public Task<FunctionScaleBeginDecision> BeginScaleAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScaleBeginRequest request,
            CancellationToken cancellationToken = default)
        {
            ScaleRequests.Add(request);
            if (ThrowOnBeginScale)
                throw new InvalidOperationException("Coordinator unavailable.");
            if (!Owns(key, request.ScalerToken))
                return Task.FromResult(ScaleDecision(FunctionScaleBeginDecisionKind.Stale));
            if (PendingScaleIntent is not null)
            {
                if (!string.Equals(PendingScaleIntent.OperationId, request.OperationId, StringComparison.Ordinal) ||
                    PendingScaleIntent.DesiredReplicas != request.DesiredReplicas ||
                    PendingScaleIntent.QuiescingEpoch != request.QuiescingEpoch)
                    return Task.FromResult(ScaleDecision(FunctionScaleBeginDecisionKind.Busy));

                return Task.FromResult(
                    new FunctionScaleBeginDecision(
                        FunctionScaleBeginDecisionKind.Granted,
                        ToLease(PendingScaleIntent),
                        0));
            }

            var isScaleDown = request.DesiredReplicas < Math.Max(DesiredReplicas ?? 0, request.ObservedReplicas);
            if (isScaleDown && (request.QuiescingEpoch is null || QuiescingIntent?.Epoch != request.QuiescingEpoch))
                return Task.FromResult(ScaleDecision(FunctionScaleBeginDecisionKind.QuiescingRequired));
            if (!isScaleDown && request.QuiescingEpoch is not null)
                return Task.FromResult(ScaleDecision(FunctionScaleBeginDecisionKind.Rejected));

            var previous = DesiredReplicas;
            DesiredReplicas = request.DesiredReplicas;
            PendingScaleIntent = new FunctionScaleIntent(
                request.OperationId,
                $"scale-{++intentSequence}",
                ++Generation,
                request.DesiredReplicas,
                previous,
                request.QuiescingEpoch,
                time.GetUtcNow(),
                time.GetUtcNow().AddMinutes(5));
            return Task.FromResult(
                new FunctionScaleBeginDecision(FunctionScaleBeginDecisionKind.Granted, ToLease(PendingScaleIntent), 0));
        }

        public Task<FunctionScaleCompleteDecision> CompleteScaleAsync(
            FunctionRevisionCoordinationKey key,
            FunctionScaleCompleteRequest request,
            CancellationToken cancellationToken = default)
        {
            ScaleCompletions.Add(request);
            if (!Owns(key, request.ScalerToken) || PendingScaleIntent is null ||
                PendingScaleIntent.IntentId != request.IntentId || PendingScaleIntent.Generation != request.Generation)
                return Task.FromResult(FunctionScaleCompleteDecision.Stale);

            if (request.Outcome == FunctionCoordinationCompletionOutcome.Failed)
                DesiredReplicas = PendingScaleIntent.PreviousDesiredReplicas;
            PendingScaleIntent = null;
            return Task.FromResult(FunctionScaleCompleteDecision.Completed);
        }

        public Task<FunctionRevisionCoordinatorSnapshot> GetSnapshotAsync(
            FunctionRevisionCoordinationKey key,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnSnapshot)
                throw new InvalidOperationException("Coordinator unavailable.");
            return Task.FromResult(
                new FunctionRevisionCoordinatorSnapshot(
                    key,
                    Incarnation,
                    Generation,
                    DesiredReplicas,
                    DateTimeOffset.MinValue,
                    new FunctionAdmissionSnapshot(
                        AdmissionRequests,
                        0,
                        new Dictionary<string, int>(HandlerRequests, StringComparer.Ordinal)),
                    null,
                    QuiescingIntent,
                    PendingScaleIntent,
                    ownerships.GetValueOrDefault(key),
                    TimeSpan.MaxValue));
        }

        public void RestartIncarnation(string incarnation)
        {
            Incarnation = incarnation;
            ownerships.Clear();
        }

        public void SeedPendingScale(int desiredReplicas, long? quiescingEpoch = null)
        {
            var previous = DesiredReplicas;
            if (quiescingEpoch is not null && QuiescingIntent is null)
                QuiescingIntent = new FunctionQuiescingIntent(
                    "recovered-quiescing",
                    "recovered-quiescing-lease",
                    quiescingEpoch.Value,
                    time.GetUtcNow(),
                    time.GetUtcNow().AddMinutes(5),
                    IsServing: true);
            DesiredReplicas = desiredReplicas;
            PendingScaleIntent = new FunctionScaleIntent(
                "recovered-scale",
                "recovered-intent",
                ++Generation,
                desiredReplicas,
                previous,
                quiescingEpoch,
                time.GetUtcNow(),
                time.GetUtcNow().AddMinutes(5));
        }

        private bool Owns(FunctionRevisionCoordinationKey key, FunctionScalerOwnershipToken token) =>
            ownerships.TryGetValue(key, out var ownership) && ownership.ExpiresAtUtc > time.GetUtcNow() &&
            string.Equals(ownership.OperationId, token.OperationId, StringComparison.Ordinal) &&
            string.Equals(ownership.OwnerId, token.OwnerId, StringComparison.Ordinal) &&
            string.Equals(ownership.LeaseId, token.LeaseId, StringComparison.Ordinal) &&
            string.Equals(ownership.CoordinatorIncarnation, token.CoordinatorIncarnation, StringComparison.Ordinal) &&
            string.Equals(token.CoordinatorIncarnation, Incarnation, StringComparison.Ordinal);

        private static FunctionScaleBeginDecision ScaleDecision(FunctionScaleBeginDecisionKind kind) =>
            new(kind, null, 0);

        private static FunctionScaleLease ToLease(FunctionScaleIntent intent) => new(
            intent.OperationId,
            intent.IntentId,
            intent.Generation,
            intent.DesiredReplicas,
            intent.ExpiresAtUtc);
    }

    private sealed class FakeKubernetesManager : IFunctionRevisionKubernetesManager
    {
        public FunctionReplicaState ReplicaState { get; set; } = new(0, 0, 0);
        public List<int> ScaleRequests { get; } = [];
        public List<long> ScaleGenerations { get; } = [];

        public FunctionRevisionKubernetesMutationOutcome ScaleResult { get; set; }
            = new FunctionRevisionKubernetesMutationCompleted();

        public bool ApplyScaleBeforeFailure { get; set; }
        public Func<FunctionRevisionInKubernetes, Task> Reading { get; set; } = _ => Task.CompletedTask;
        public Func<CancellationToken, Task> Scaling { get; set; } = _ => Task.CompletedTask;
        public Action Scaled { get; set; } = () => { };

        public Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string?> ReadStartProblemAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<FunctionRevisionKubernetesMutationOutcome> UpdateNetworkPolicyWaitAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> DeleteAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleProvisioningAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The scaler must use a fenced coordination generation.");

        public async Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default)
        {
            await Scaling(cancellationToken);
            ScaleRequests.Add(replicas);
            ScaleGenerations.Add(coordinationGeneration);
            if (ScaleResult is FunctionRevisionKubernetesMutationCompleted || ApplyScaleBeforeFailure)
                ReplicaState = ReplicaState with
                {
                    Desired = replicas,
                    GenerationObserved = false,
                    CoordinationGeneration = coordinationGeneration,
                };
            Scaled();
            return ScaleResult;
        }

        public async Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default)
        {
            await Reading(revision);
            return ReplicaState;
        }
    }

    private sealed class FakeAgentClient : IFunctionAgentClient
    {
        public Func<FunctionEndpoint, FunctionAgentStatusResponse?> StatusFactory { get; set; }
            = endpoint => ValidStatus(endpoint);

        public Task<FunctionAgentProtocolResponse<FunctionAgentStatusResponse>> GetStatusAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken)
        {
            var status = StatusFactory(endpoint);
            return Task.FromResult(
                status is null
                    ? new FunctionAgentProtocolResponse<FunctionAgentStatusResponse>(
                        HttpStatusCode.ServiceUnavailable,
                        null,
                        new FunctionProtocolError("unavailable", "Unavailable", true))
                    : new FunctionAgentProtocolResponse<FunctionAgentStatusResponse>(HttpStatusCode.OK, status, null));
        }

        public Task<FunctionAgentProtocolResponse<FunctionAgentMetadataResponse>> GetMetadataAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<ReserveFunctionAttemptResponse>> ReserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            ReserveFunctionAttemptRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<StartFunctionAttemptResponse>> ExecuteAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            ExecuteFunctionAttemptRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FunctionAgentProtocolResponse<FunctionAttemptStatusResponse>> ObserveAsync(
            FunctionEndpoint endpoint,
            FunctionApp app,
            FunctionRevision revision,
            string attemptId,
            int waitUpToMilliseconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MutableTimeProvider(
        DateTimeOffset utcNow
    ) : TimeProvider
    {
        private readonly ConcurrentQueue<(DateTimeOffset Due, Action Fire)> timers = new();
        private DateTimeOffset utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state));
            timers.Enqueue((utcNow + dueTime, timer.Fire));
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            utcNow += duration;
            foreach (var (_, fire) in timers.Where(timer => timer.Due <= utcNow))
                fire();
        }

        private sealed class ManualTimer(
            Action fire
        ) : ITimer
        {
            private int done;

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => done = 1;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            public void Fire()
            {
                if (Interlocked.Exchange(ref done, 1) == 0)
                    fire();
            }
        }
    }
}
