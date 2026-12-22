// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Actors;

/// <summary>What a tenant resource command does to its resource. Creating and changing it are both an apply.</summary>
public enum ResourceCommandEffect
{
    Apply,
    Remove,
}

/// <summary>The resource a command changes, named the way a manifest names it.</summary>
public sealed record ResourceCommandTarget(
    string TenantId,
    string Kind,
    string Name,
    ResourceCommandEffect Effect
);

/// <summary>
///     Work without a user, such as one GitOps operation. It holds an authority that was granted before the command and
///     may send only the commands that authority covers. It has no tenant membership and no role.
/// </summary>
public abstract record AutomationActor : Actor
{
    public abstract bool Covers(ResourceCommandTarget target);
}
