// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class PodStartStatesTests
{
    [Fact]
    public void NamesTheReasonOfAPodThatCannotLoadItsImage() => Assert.Equal(
        "Pod states: phase=Pending, reason=none, scheduling=none, containers=main:waiting:ImagePullBackOff:none",
        PodStartStates.Describe(
            [Pod("Pending", main: [Waiting("ImagePullBackOff", "image-canary")])],
            ["event-canary"]));

    [Fact]
    public void NamesTheReasonOfAPodThatWaitsInAnInitContainer() => Assert.Equal(
        "Pod states: phase=Pending, reason=none, scheduling=none, " +
        "containers=init:waiting:CrashLoopBackOff:OOMKilled+main:waiting:PodInitializing:none",
        PodStartStates.Describe(
            [
                Pod(
                    "Pending",
                    init: [Ended(0, "Completed"), Waiting("CrashLoopBackOff", last: "OOMKilled")],
                    main: [Waiting("PodInitializing")]),
            ],
            []));

    [Fact]
    public void NamesTheReasonOfAPodWithoutANode() => Assert.Equal(
        "Pod states: phase=Pending, reason=none, scheduling=Unschedulable, containers=none",
        PodStartStates.Describe(
            [Pod("Pending", conditions: [Condition("PodScheduled", "False", "Unschedulable")])],
            []));

    [Fact]
    public void LeavesOutReadyAndFinishedPods()
    {
        var ready = Pod("Running", conditions: [Condition("Ready", "True"), Condition("PodScheduled", "True")]);

        Assert.Equal("Pod states: none", PodStartStates.Describe([ready, Pod("Succeeded")], []));
        Assert.Equal(
            "Pod states: phase=Failed, reason=Evicted, scheduling=none, containers=main:terminated:Error:none+main:running:none:none",
            PodStartStates.Describe(
                [
                    ready,
                    Pod(
                        "Failed",
                        "Evicted",
                        main:
                        [
                            Ended(1, "Error"),
                            new V1ContainerStatus
                                { State = new V1ContainerState { Running = new V1ContainerStateRunning() } }
                        ])
                ],
                []));
    }

    [Theory]
    [InlineData("toomanyrequests: canary", null)]
    [InlineData(null, "Failed to pull image canary: 429 Too Many Requests")]
    public void SaysOnlyThatARegistryRefusedTheDownload(string? containerMessage, string? eventMessage) => Assert.Equal(
        "Pod states: pull-limit; phase=Pending, reason=none, scheduling=none, containers=main:waiting:ErrImagePull:none",
        PodStartStates.Describe([Pod("Pending", main: [Waiting("ErrImagePull", containerMessage)])], [eventMessage]));

    [Fact]
    public void NeverRepeatsATextThatIsNotOneWord()
    {
        var line = PodStartStates.Describe(
            [
                Pod(
                    "phase canary",
                    "192.0.2.1",
                    main: [Waiting("canary/image:1", last: "canary\nPod states: none")],
                    conditions: [Condition("PodScheduled", "False", "node-canary")]),
            ],
            []);

        Assert.Equal(
            "Pod states: phase=unlisted, reason=unlisted, scheduling=unlisted, containers=main:waiting:unlisted:unlisted",
            line);
    }

    [Fact]
    public void KeepsTheLineShort()
    {
        var pod = Pod("Pending", main: Enumerable.Repeat(Waiting("ErrImagePull"), 20).ToArray());

        var line = PodStartStates.Describe(Enumerable.Repeat(pod, 20), []);

        Assert.Equal(12, line.Split("phase=").Length - 1);
        Assert.Equal(12 * 8, line.Split("main:").Length - 1);
    }

    private static V1Pod Pod(
        string phase,
        string? reason = null,
        V1ContainerStatus[]? init = null,
        V1ContainerStatus[]? main = null,
        V1PodCondition[]? conditions = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = "pod-canary", NamespaceProperty = "namespace-canary" },
        Spec = new V1PodSpec { NodeName = "node-canary" },
        Status = new V1PodStatus
        {
            Phase = phase,
            Reason = reason,
            Message = "status-canary",
            InitContainerStatuses = init,
            ContainerStatuses = main,
            Conditions = conditions,
        },
    };

    private static V1ContainerStatus Waiting(
        string reason,
        string? message = null,
        string? last = null) => new()
    {
        Name = "container-canary",
        Image = "image-canary",
        State = new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = reason, Message = message } },
        LastState = last is null
            ? null
            : new V1ContainerState { Terminated = new V1ContainerStateTerminated { ExitCode = 137, Reason = last } },
    };

    private static V1ContainerStatus Ended(int exitCode, string reason) => new()
    {
        State = new V1ContainerState
            { Terminated = new V1ContainerStateTerminated { ExitCode = exitCode, Reason = reason } },
    };

    private static V1PodCondition Condition(
        string type,
        string status,
        string? reason = null) => new() { Type = type, Status = status, Reason = reason };
}
