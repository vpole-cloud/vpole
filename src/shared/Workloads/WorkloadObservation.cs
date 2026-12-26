// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Pole.Workloads;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ObservedWorkload), "Observed")]
[JsonDerivedType(typeof(UnavailableWorkloadObservation), "Unavailable")]
public closed record WorkloadObservation;

public sealed record UnavailableWorkloadObservation(
    string Reason
) : WorkloadObservation;

public sealed record ObservedWorkload(
    bool Ready,
    bool RolloutCurrent,
    int DesiredReplicas,
    int CurrentReplicas,
    int UpdatedReplicas,
    int ReadyReplicas,
    int AvailableReplicas,
    bool PodsTruncated,
    IReadOnlyList<ObservedWorkloadPod> Pods,
    IReadOnlyList<ObservedWorkloadEvent> Events,
    string? EventsUnavailableReason
) : WorkloadObservation
{
    /// <summary>The caller did not ask for events, so their absence says nothing about the workload.</summary>
    public const string EventsNotRequested = "NotRequested";

    public ObservedWorkload WithoutEvents() => this with
    {
        Events = [], EventsUnavailableReason = EventsNotRequested,
    };
}

/// <param name="ReleaseId">
///     The release whose configuration the pod runs. Null when the controller does not record one or it is not known.
/// </param>
public sealed record ObservedWorkloadPod(
    string Name,
    string Phase,
    bool Ready,
    bool CurrentGeneration,
    int RestartCount,
    IReadOnlyList<string> Reasons,
    string? ReleaseId = null
);

public sealed record ObservedWorkloadEvent(
    string Reason,
    int Count,
    DateTime? LastSeenAtUtc
);
