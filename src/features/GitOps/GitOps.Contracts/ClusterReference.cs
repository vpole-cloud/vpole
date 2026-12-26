// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.GitOps.Contracts;

/// <summary>
///     The reference of a declaration to the cluster that vPole manages. No manifest names it. Pinned like any other
///     reference, it makes an approved plan stale when the settings of the cluster change.
/// </summary>
public static class ClusterReference
{
    public static ResourceAddress Address { get; } = new("Cluster", "cluster");
}
