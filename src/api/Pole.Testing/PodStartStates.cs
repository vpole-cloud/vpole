// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using k8s.Models;

namespace Pole.Testing;

/// <summary>
///     Says why pods are not ready, as one line at the end of a failure. scripts/export_test_evidence.py reads only this line
///     and proves each word again from its own list, so names and messages never leave CI.
/// </summary>
public static partial class PodStartStates
{
    public const string Unavailable = "Pod states: unavailable";
    private const string None = "none";
    private const int MaximumPods = 12;
    private const int MaximumContainers = 8;

    /// <param name="pods">All pods of the namespace. Ready and finished pods are left out.</param>
    /// <param name="messages">Texts of events. They only tell whether a registry refused a download because of its limit.</param>
    public static string Describe(IEnumerable<V1Pod> pods, IEnumerable<string?> messages)
    {
        var waiting = pods.Where(pod => !IsReady(pod)).Take(MaximumPods).ToArray();
        var limited = messages.Concat(waiting.SelectMany(AllStatuses).Select(status => status.State?.Waiting?.Message))
            .Any(message => message is not null && ContainerStartFailure.PullLimit().IsMatch(message));
        var states = waiting.Length == 0 ? None : string.Join("; ", waiting.Select(Describe));
        return $"Pod states: {(limited ? "pull-limit; " : "")}{states}";
    }

    private static string Describe(V1Pod pod)
    {
        var scheduling = pod.Status?.Conditions?.FirstOrDefault(condition =>
            condition is { Type: "PodScheduled", Status: "False" });
        var containers = Statuses(pod.Status?.InitContainerStatuses, "init")
            .Concat(Statuses(pod.Status?.ContainerStatuses, "main"))
            .Take(MaximumContainers)
            .ToArray();
        return
            $"phase={Word(pod.Status?.Phase)}, reason={Word(pod.Status?.Reason)}, scheduling={Word(scheduling?.Reason)}, " +
            $"containers={(containers.Length == 0 ? None : string.Join("+", containers))}";
    }

    private static IEnumerable<string> Statuses(IEnumerable<V1ContainerStatus>? statuses, string kind) =>
        from status in statuses ?? []
        where !status.Ready && !(kind == "init" && status.State?.Terminated is { ExitCode: 0 })
        let state = status.State switch
        {
            { Waiting: { } waiting } => $"waiting:{Word(waiting.Reason)}",
            { Terminated: { } terminated } => $"terminated:{Word(terminated.Reason)}",
            { Running: not null } => $"running:{None}",
            _ => $"unknown:{None}",
        }
        // CrashLoopBackOff alone does not say how the container ended before.
        select $"{kind}:{state}:{Word(status.LastState?.Terminated?.Reason)}";

    private static IEnumerable<V1ContainerStatus> AllStatuses(V1Pod pod) =>
        (pod.Status?.InitContainerStatuses ?? []).Concat(pod.Status?.ContainerStatuses ?? []);

    private static bool IsReady(V1Pod pod) => pod.Status?.Phase == "Succeeded" ||
        pod.Status?.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true;

    /// <summary>A reason is one word by the rules of Kubernetes. Another text would break the form of the line.</summary>
    private static string Word(string? reason) => string.IsNullOrEmpty(reason) ? None :
        Reason().IsMatch(reason) ? reason : ContainerStartFailure.Unlisted;

    [GeneratedRegex(@"\A[A-Za-z]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Reason();
}
