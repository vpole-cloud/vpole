// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Runtime.Kubernetes;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionStartProblemTests
{
    [Fact]
    public void Every_published_reason_is_one_that_the_shared_reader_lets_out() => Assert.All(
        FunctionStartProblem.Reasons,
        reason => Assert.Equal(reason, KubernetesWorkloadObservation.SafeReason(reason)));

    [Theory]
    [InlineData("InvalidImageName")]
    [InlineData("ErrImagePull")]
    [InlineData("ImagePullBackOff")]
    [InlineData("CreateContainerConfigError")]
    [InlineData("CreateContainerError")]
    [InlineData("RunContainerError")]
    [InlineData("CrashLoopBackOff")]
    [InlineData("ContainerCreating")]
    [InlineData("PodInitializing")]
    public void Waiting_container_gives_its_reason(string reason) => Assert.Equal(
        reason,
        FunctionStartProblem.Find([Pod(Waiting(reason, "registry.example/secret: denied"))]));

    [Theory]
    [InlineData("Error")]
    [InlineData("Completed")]
    [InlineData("OOMKilled")]
    public void Stopped_container_gives_its_reason_also_when_it_runs_again(string reason)
    {
        Assert.Equal(reason, FunctionStartProblem.Find([Pod(Stopped(reason))]));
        Assert.Equal(reason, FunctionStartProblem.Find([Pod(Running(), last: Stopped(reason))]));
    }

    [Theory]
    [InlineData("container has runAsNonRoot and image will run as root", "ImageRunsAsRoot")]
    [InlineData("container has runAsNonRoot and image has non-numeric user (app)", "ImageUserNotNumeric")]
    [InlineData("secret \"orders-db\" not found", "CreateContainerConfigError")]
    public void Message_of_Kubernetes_is_only_read(string message, string reason) => Assert.Equal(
        reason,
        FunctionStartProblem.Find([Pod(Waiting("CreateContainerConfigError", message))]));

    [Fact]
    public void Kill_for_memory_is_not_lost_when_the_container_waits_for_its_next_start() => Assert.Equal(
        "OOMKilled",
        FunctionStartProblem.Find([Pod(Waiting("CrashLoopBackOff"), last: Stopped("OOMKilled"))]));

    [Fact]
    public void Pod_without_a_node_is_unschedulable()
    {
        var pod = Pod(state: null);
        pod.Status.Conditions =
        [
            new V1PodCondition
            {
                Type = "PodScheduled",
                Status = "False",
                Reason = "Unschedulable",
                Message = "0/3 nodes are available: 3 Insufficient cpu.",
            },
        ];

        Assert.Equal("Unschedulable", FunctionStartProblem.Find([pod]));
    }

    [Fact]
    public void Earlier_reason_in_the_list_wins_whatever_the_order_of_the_pods()
    {
        var pods = FunctionStartProblem.Reasons
            .Where(reason => reason is not ("ImageRunsAsRoot" or "ImageUserNotNumeric" or "Unschedulable"
                or "WaitingForNetworkPolicy"))
            .Select(reason => (Reason: reason, Pod: Pod(Waiting(reason))))
            .ToArray();

        for (var first = 0; first < pods.Length; first++)
        {
            Assert.Equal(pods[first].Reason, FunctionStartProblem.Find(pods[first..].Select(item => item.Pod)));
            Assert.Equal(
                pods[first].Reason,
                FunctionStartProblem.Find(pods[first..].Reverse().Select(item => item.Pod)));
        }
    }

    /// <summary>The tenant has no part in the wait, also when the cluster cannot load its image.</summary>
    [Theory]
    [InlineData("ErrImagePull")]
    [InlineData("CrashLoopBackOff")]
    [InlineData(null)]
    public void Pod_that_the_wait_holds_is_only_waiting(string? stateOfTheWait)
    {
        var held = Pod(Waiting("PodInitializing"));
        held.Status.InitContainerStatuses =
        [
            new V1ContainerStatus
            {
                Name = NetworkPolicyWait.WorkloadContainer,
                State = stateOfTheWait is null ? Running() : Waiting(stateOfTheWait),
            },
        ];

        Assert.Equal("WaitingForNetworkPolicy", FunctionStartProblem.Find([held]));
        Assert.Equal("CrashLoopBackOff", FunctionStartProblem.Find([held, Pod(Waiting("CrashLoopBackOff"))]));
    }

    [Fact]
    public void Nothing_is_guessed_without_a_known_reason()
    {
        var deleted = Pod(Waiting("ErrImagePull"));
        deleted.Metadata.DeletionTimestamp = DateTime.UnixEpoch;

        Assert.Null(FunctionStartProblem.Find([]));
        Assert.Null(FunctionStartProblem.Find([deleted]));
        Assert.Null(FunctionStartProblem.Find([Pod(Running())]));
        Assert.Null(FunctionStartProblem.Find([Pod(Waiting("SomethingNew", "token=secret"))]));
        // The shared reader knows this one, but it says nothing about a start.
        var unready = Pod(Running());
        unready.Status.Conditions =
        [
            new V1PodCondition { Type = "Ready", Status = "False", Reason = "ContainersNotReady" },
        ];
        Assert.Null(FunctionStartProblem.Find([unready]));
    }

    /// <summary>Its address did not reach Pole, for example after a restart. That is no fault of the function.</summary>
    [Theory]
    [InlineData("OOMKilled")]
    [InlineData("Error")]
    public void Ready_pod_is_not_blamed_for_an_earlier_stop(string earlier)
    {
        var ready = Pod(Running(), last: Stopped(earlier));
        ready.Status.Phase = "Running";
        ready.Status.ContainerStatuses[0].Ready = true;
        ready.Status.Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }];

        Assert.Null(FunctionStartProblem.Find([ready]));
        Assert.Null(FunctionStartProblem.Find([ready, Pod(Waiting("CrashLoopBackOff"))]));
    }

    private static V1Pod Pod(V1ContainerState? state, V1ContainerState? last = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = "pod" },
        Status = new V1PodStatus
        {
            Phase = "Pending",
            ContainerStatuses = state is null
                ? null
                : [new V1ContainerStatus { Name = "function", State = state, LastState = last }],
        },
    };

    private static V1ContainerState Waiting(string reason, string? message = null) => new()
    {
        Waiting = new V1ContainerStateWaiting { Reason = reason, Message = message },
    };

    private static V1ContainerState Stopped(string reason) => new()
    {
        Terminated = new V1ContainerStateTerminated { Reason = reason, ExitCode = 1 },
    };

    private static V1ContainerState Running() => new() { Running = new V1ContainerStateRunning() };
}
