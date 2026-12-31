// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Features.Core.Kubernetes;

namespace Pole.Features.Functions.Runtime.Kubernetes;

/// <summary>Why no instance of a revision became ready, as one of the reasons that the API publishes.</summary>
public static class FunctionStartProblem
{
    private const string OutOfMemory = "OOMKilled";

    /// <summary>
    ///     Only these reasons leave the server. The first one that any pod has wins: a problem that somebody must fix goes
    ///     before one that may pass by itself.
    /// </summary>
    public static readonly IReadOnlyList<string> Reasons =
    [
        KubernetesWorkloadObservation.ImageRunsAsRoot,
        KubernetesWorkloadObservation.ImageUserNotNumeric,
        "InvalidImageName",
        "ErrImagePull",
        "ImagePullBackOff",
        "CreateContainerConfigError",
        "CreateContainerError",
        "RunContainerError",
        OutOfMemory,
        "CrashLoopBackOff",
        "Error",
        "Completed",
        "Unschedulable",
        KubernetesWorkloadObservation.WaitingForNetworkPolicy,
        "ContainerCreating",
        "PodInitializing",
    ];

    /// <returns>Null when no pod has a known reason, so that nobody has to guess.</returns>
    public static string? Find(IEnumerable<V1Pod> pods)
    {
        var found = pods.Where(pod => pod.Metadata.DeletionTimestamp is null)
            .SelectMany(ReasonsOf)
            .ToHashSet(StringComparer.Ordinal);
        return Reasons.FirstOrDefault(found.Contains);
    }

    private static IEnumerable<string> ReasonsOf(V1Pod pod)
    {
        var reasons = KubernetesWorkloadObservation.SummarizePod(pod, currentGeneration: true).Reasons;
        // Soon after the kill, the state is only CrashLoopBackOff.
        return pod.Status?.ContainerStatuses?.Any(container =>
            container.LastState?.Terminated?.Reason == OutOfMemory) == true
            ? reasons.Append(OutOfMemory)
            : reasons;
    }
}
