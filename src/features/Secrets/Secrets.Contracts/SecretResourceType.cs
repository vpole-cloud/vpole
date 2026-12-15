// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Secrets.Contracts;

/// <summary>
///     The resource type of a Secret. Another feature names it to target a Secret in a multi-resource operation,
///     such as a backup destination that is granted its credential keys.
/// </summary>
public static class SecretResourceType
{
    public static ResourceTypeId Id { get; } = ResourceTypeId.Create("pole/secret");
}
