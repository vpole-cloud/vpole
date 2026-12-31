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

    /// <returns>
    ///     Null when no pod has a known reason, so that nobody has to guess. Also null when a pod is ready: then only its
    ///     address did not reach Pole, and an earlier stop of its container is not the cause.
    /// </returns>
    public static string? Find(IEnumerable<V1Pod> pods)
    {
        var summaries = pods.Where(pod => pod.Metadata.DeletionTimestamp is null)
            .Select(pod =>
                (Pod: pod, Summary: KubernetesWorkloadObservation.SummarizePod(pod, currentGeneration: true)))
            .ToArray();
        if (summaries.Any(item => item.Summary.Ready))
            return null;

        var found = summaries.SelectMany(item => ReasonsOf(item.Pod, item.Summary.Reasons))
            .ToHashSet(StringComparer.Ordinal);
        return Reasons.FirstOrDefault(found.Contains);
    }

    // Soon after the kill, the state is only CrashLoopBackOff.
    private static IEnumerable<string> ReasonsOf(V1Pod pod, IEnumerable<string> reasons) =>
        pod.Status?.ContainerStatuses?.Any(container => container.LastState?.Terminated?.Reason == OutOfMemory) == true
            ? reasons.Append(OutOfMemory)
            : reasons;
}
