// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceConnections.Application.Topology;

internal enum ConnectionTopologyKind
{
    Eligible, SourceHasNoPlacements, DestinationTargetMissing,
}

internal static class ResourceConnectionTopology
{
    /// <summary>A null target means that the resource has no placement.</summary>
    internal static ConnectionTopologyKind Evaluate(string? sourceTarget, string? destinationTarget) =>
        sourceTarget is null ? ConnectionTopologyKind.SourceHasNoPlacements :
        sourceTarget == destinationTarget ? ConnectionTopologyKind.Eligible :
        ConnectionTopologyKind.DestinationTargetMissing;
}
