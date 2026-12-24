// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Contracts;

public sealed record ResourceDeletionConnectionsRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

/// <summary>
///     The connections that deleting a resource removes. The confirmation covers all of them, also those the caller may
///     not read, of which only the number is known. It is null when there are none.
/// </summary>
public sealed record ResourceDeletionConnections(
    string? Confirmation,
    IReadOnlyList<ResourceDeletionConnection> Visible,
    int HiddenCount
);

public sealed record ResourceDeletionConnection(
    string Id,
    string Name,
    ConnectedResource Source,
    ConnectedResource Destination
);

/// <summary>A resource at one end of a connection. The name is null when the resource is no longer registered.</summary>
public sealed record ConnectedResource(
    string ResourceType,
    string ResourceId,
    string? Name
);

/// <summary>What a signed-in user must confirm before the resource is deleted.</summary>
public delegate Task<ResourceDeletionConnections> LoadResourceDeletionConnections(
    ResourceDeletionConnectionsRequest request,
    CancellationToken cancellationToken);

/// <summary>
///     The current confirmation, read in the transaction of the deletion. That transaction must also write the
///     resource's registration, as a new connection does, so a connection cannot appear after this read.
/// </summary>
public delegate Task<string?> LoadResourceDeletionConfirmation(
    ResourceDeletionConnectionsRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
