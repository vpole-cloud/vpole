// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceConnections.Contracts;

/// <summary>The audit actions that an operation of another feature can record for its connections.</summary>
public static class ResourceConnectionAuditActions
{
    /// <summary>A restore records it for each connection that cannot come back.</summary>
    public const string DeletionRequested = "pole/resource-connection.deletion-requested";
}
