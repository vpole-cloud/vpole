// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Multitenancy.Primitives;

/// <summary>
///     A tenant-owned root document that always belongs to exactly one resource group. The group never
///     changes after creation. The concrete property keeps its BSON mapping; F# records implement this
///     interface explicitly with a mapped property of the same name.
/// </summary>
public interface IResourceGroupOwned : ITenantOwned
{
    string ResourceGroupId { get; }
}
