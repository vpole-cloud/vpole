// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceConnections.Application.Topology;

internal enum ConnectionTopologyKind
{
    Eligible, SourceHasNoPlacements, DestinationHasNoPlacement,
}

internal static class ResourceConnectionTopology
{
    /// <summary>Everything runs in one cluster, so two resources can be connected as soon as both are placed.</summary>
    internal static ConnectionTopologyKind Evaluate(bool sourcePlaced, bool destinationPlaced) => !sourcePlaced
        ?
        ConnectionTopologyKind.SourceHasNoPlacements
        : destinationPlaced
            ? ConnectionTopologyKind.Eligible
            : ConnectionTopologyKind.DestinationHasNoPlacement;
}
