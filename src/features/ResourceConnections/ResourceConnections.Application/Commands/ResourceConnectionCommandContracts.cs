// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;
using Pole.Features.ResourceConnections.Application.Connections;

namespace Pole.Features.ResourceConnections.Application.Commands;

/// <summary>The connection a command created or started to delete, with its generation afterwards.</summary>
public sealed record ResourceConnectionSaved(
    string ConnectionId,
    long Generation
);

/// <summary>No connection has this name, or it was removed after the command was authorized.</summary>
public sealed record ResourceConnectionNameNotFound(
    string Name
);

/// <summary>The connection has another generation than the command accepts, or is another one with the same name.</summary>
public sealed record ResourceConnectionVersionChanged(
    string ConnectionId
);

/// <summary>Everything a connection command can be refused for. REST and GitOps translate it to their own answers.</summary>
public union ResourceConnectionCommandError(
    ResourceConnectionNameNotFound,
    ConnectionNameAlreadyExists,
    ConnectionSourceUnsupported,
    ConnectionEndpointUnsupported,
    ConnectionResourceMissing,
    ConnectionSourceHasNoPlacements,
    ConnectionPlacementDeleting,
    ConnectionDestinationTargetMissing,
    ConnectionDestinationTargetAmbiguous,
    ResourceConnectionVersionChanged,
    ResourceConnectionDeletionConflict,
    ResourceConnectionGitOwned,
    ActorDeclined);

public union ResourceConnectionCommandOutcome(ResourceConnectionSaved, ResourceConnectionCommandError);
