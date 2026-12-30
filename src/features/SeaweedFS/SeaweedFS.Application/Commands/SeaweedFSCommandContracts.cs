// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>Where a new instance runs. A name that is not given means the default.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeaweedFSPlacementSpec(
    string? ComputeProfile = null,
    string? IsolationScope = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeaweedFSStorageSpec(
    int SizeGb,
    string Profile
);

/// <summary>An existing cluster for the filer metadata of a replicated instance. Without it, the instance gets its own.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeaweedFSMetadataSpec(
    string? PostgresCluster = null
);

/// <summary>The command is saved. The reconciler applies it later.</summary>
/// <param name="LostConnections">Only after a restore.</param>
public sealed record SeaweedFSSaved(
    string SeaweedFSId,
    PlacementSummaryDto Placement,
    LostResourceConnections? LostConnections = null
);

public enum SeaweedFSReference
{
    IsolationScope,
    ComputeProfile,
    StorageProfile,
    MetadataPostgres,
}

/// <summary>Nothing with this name can be used, or the accepted plan has no ID for it.</summary>
public sealed record SeaweedFSReferenceUnavailable(
    SeaweedFSReference Reference,
    string Name
);

public sealed record SeaweedFSRuntimeClassUnsupported;

public sealed record SeaweedFSNameNotFound(
    string Name
);

/// <summary>The instance is not in the version that the client expects.</summary>
public sealed record SeaweedFSRevisionChanged(
    string SeaweedFSId
);

/// <summary>The instance changed while the command ran, and the client gave no version.</summary>
public sealed record SeaweedFSUpdateConflict(
    string SeaweedFSId
);

/// <summary>The instance is being deleted.</summary>
public sealed record SeaweedFSUpdateUnavailable(
    string SeaweedFSId
);

/// <summary>The instance is not being deleted, or its time to restore it is over.</summary>
public sealed record SeaweedFSRestoreUnavailable(
    string SeaweedFSId
);

/// <summary>The instance is not deleted, so its data cannot be erased.</summary>
public sealed record SeaweedFSEraseUnavailable(
    string SeaweedFSId
);

/// <summary>The instance has connections that the user did not confirm, or the confirmed list is outdated.</summary>
public sealed record SeaweedFSConnectionsNotConfirmed(
    string SeaweedFSId
);

public enum SeaweedFSFixedField
{
    Mode,
    StorageSize,
    StorageProfile,
    ComputeProfile,
    MetadataPostgres,
}

/// <summary>The command gives another value for a field that is fixed at creation.</summary>
public sealed record SeaweedFSFixedFieldChanged(
    string SeaweedFSId,
    SeaweedFSFixedField Field
);

public sealed record SeaweedFSGitOwnedConfiguration(
    string SeaweedFSId
);

public union SeaweedFSCommandError(
    SeaweedFSNameNotFound,
    SeaweedFSServiceNameAlreadyExists,
    SeaweedFSReferenceUnavailable,
    SeaweedFSRuntimeClassUnsupported,
    DeploymentTargetNewWorkloadAdmissionError,
    ComputeProfileResolutionError,
    StorageProfileResolutionError,
    ResourceRegistrationMutationError,
    CreateResourceDeploymentError,
    ResourceDeploymentMutationError,
    PostgresManagedDatabaseUnavailable,
    PostgresManagedDatabaseIneligible,
    PostgresManagedDatabaseChanged,
    PostgresManagedDatabaseProtectionUnavailable,
    ManagedSecretEncryptionUnavailable,
    ManagedSecretReferenceRejected,
    ManagedSecretChanged,
    ManagedSecretUnavailable,
    SeaweedFSRevisionChanged,
    SeaweedFSUpdateConflict,
    SeaweedFSUpdateUnavailable,
    SeaweedFSRestoreUnavailable,
    SeaweedFSEraseUnavailable,
    SeaweedFSConnectionsNotConfirmed,
    SeaweedFSFixedFieldChanged,
    SeaweedFSGitOwnedConfiguration,
    QuotaExecutionError,
    ActorDeclined);

public union SeaweedFSCommandOutcome(SeaweedFSSaved, SeaweedFSCommandError);
