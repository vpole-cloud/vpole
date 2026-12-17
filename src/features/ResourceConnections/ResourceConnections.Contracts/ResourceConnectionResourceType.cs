// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Contracts;

/// <summary>
///     The resource type of a connection. Another feature names it to target a connection in a multi-resource
///     operation, such as a web service that starts to use the connection's values.
/// </summary>
public static class ResourceConnectionResourceType
{
    public static ResourceTypeId Id { get; } = ResourceTypeId.Create("pole/resource-connection");
}
