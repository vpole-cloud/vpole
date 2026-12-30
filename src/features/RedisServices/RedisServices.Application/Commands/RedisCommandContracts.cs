// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.RedisServices.Application.Commands;

/// <summary>Where a new service runs, by name. What is left out gets the platform's or the group's default.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RedisPlacementSpec(
    string? ComputeProfile = null,
    string? IsolationScope = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RedisStorageSpec(
    int SizeGb,
    string Profile
);

/// <summary>The service a command created or changed, with its placement.</summary>
/// <param name="LostConnections">Only after a restore.</param>
public sealed record RedisSaved(
    string RedisId,
    PlacementSummaryDto Placement,
    LostResourceConnections? LostConnections = null
);

public enum RedisReference
{
    IsolationScope,
    ComputeProfile,
    StorageProfile,
}

/// <summary>The command names something that does not exist or that a new service may not use.</summary>
public sealed record RedisReferenceUnavailable(
    RedisReference Reference,
    string Name
);

/// <summary>No service has this name, or another service took it after the command was authorized.</summary>
public sealed record RedisNameNotFound(
    string Name
);

/// <summary>The service has another revision than the command accepts, or is another service with the same name.</summary>
public sealed record RedisRevisionChanged(
    string RedisId
);

public sealed record RedisUpdateUnavailable(
    string RedisId
);

/// <summary>The service is not deleted, or its deletion deadline has passed.</summary>
public sealed record RedisRestoreUnavailable(
    string RedisId
);

/// <summary>The service is not deleted, so there is nothing to erase yet.</summary>
public sealed record RedisEraseUnavailable(
    string RedisId
);

public sealed record RedisStorageProfileChangeNotAllowed(
    string RedisId
);

public sealed record RedisStorageResizeUnsupported(
    string RedisId
);

public sealed record RedisDeletionResourceDeploymentMissing(
    string RedisId
);

/// <summary>The connections that the deletion removes were not confirmed, or changed since they were.</summary>
public sealed record RedisConnectionsNotConfirmed(
    string RedisId
);

/// <summary>Everything a Redis command can be refused for. REST and GitOps translate it to their own answers.</summary>
public union RedisCommandError(
    RedisNameNotFound,
    RedisServiceNameAlreadyExists,
    RedisReferenceUnavailable,
    DeploymentTargetNewWorkloadAdmissionError,
    ComputeProfileResolutionError,
    StorageProfileResolutionError,
    ResourceRegistrationMutationError,
    CreateResourceDeploymentError,
    ResourceDeploymentMutationError,
    RedisRevisionChanged,
    RedisUpdateConflict,
    RedisUpdateUnavailable,
    RedisRestoreUnavailable,
    RedisEraseUnavailable,
    RedisStorageProfileChangeNotAllowed,
    RedisStorageResizeUnsupported,
    RedisGitOwnedConfiguration,
    RedisConnectionsNotConfirmed,
    RedisSecretBindingRemovalRequired,
    RedisDeletionConflict,
    RedisDeletionResourceDeploymentMissing,
    QuotaExecutionError,
    ActorDeclined);

public union RedisCommandOutcome(RedisSaved, RedisCommandError);
