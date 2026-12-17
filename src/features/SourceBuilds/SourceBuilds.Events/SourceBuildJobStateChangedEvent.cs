// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.SourceBuilds.Events;

/// <summary>A build changed state. <see cref="ResourceGroupId" /> is the group the job stored when it was queued.</summary>
[EntityName("pole.source-builds/v1/source-build-job-state-changed")]
public sealed record SourceBuildJobStateChangedEvent(
    string BuildJobId,
    string WebServiceId,
    string State,
    DateTime UpdatedAtUtc,
    string ResourceGroupId
) : IPoleEvent
{
    public EventCore EventCore { get; init; } = EventCore.Create();
}
