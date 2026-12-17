// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.ResourceConnections.Events;

/// <summary>The connection's two groups, stored when it was created, address its realtime hints.</summary>
[EntityName("pole.resource-connections/v1/resource-connection-reconciliation-requested")]
public sealed record ResourceConnectionReconciliationRequestedEvent(
    string ConnectionId,
    long Generation,
    string SourceResourceGroupId,
    string DestinationResourceGroupId
) : IPoleEvent
{
    public EventCore EventCore { get; init; } = EventCore.Create();
}
