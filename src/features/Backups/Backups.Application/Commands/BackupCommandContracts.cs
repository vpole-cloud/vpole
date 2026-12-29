// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Pole.Actors;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>The stored version of a destination or a policy that an automation actor accepted for a removal.</summary>
public sealed record AcceptedBackupVersion(
    string Id,
    long Revision
);

public sealed record BackupSaved(
    string Id,
    long Revision,
    bool Changed
);

/// <summary>There is no destination or policy with this name, or another one took the name after the authorization.</summary>
public sealed record BackupNameNotFound(
    string Kind,
    string Name
);

/// <summary>The stored version is none of those that the sender expects.</summary>
public sealed record BackupRevisionChanged(
    string Id
);

/// <summary>The resource is no longer the one that an automation actor accepted.</summary>
public sealed record BackupUpdateConflict(
    string Id
);

/// <summary>A destination keeps this field for its whole life. It names the field and never a value.</summary>
public sealed record BackupDestinationFieldFixed(
    string Field
);

public union BackupCommandError(
    BackupNameNotFound,
    BackupRevisionChanged,
    BackupUpdateConflict,
    BackupDestinationNameAlreadyExists,
    BackupDestinationScopeUnavailable,
    BackupDestinationRegistrationConflict,
    BackupDestinationCredentialGrantDenied,
    BackupCredentialKeysMissing,
    BackupDestinationFieldFixed,
    BackupDestinationInUse,
    BackupDestinationCleanupPending,
    BackupDestinationGitOwned,
    BackupPolicyNameAlreadyExists,
    BackupPolicySourceAlreadyBound,
    BackupPolicyDestinationUnavailable,
    BackupPolicyStopping,
    BackupPolicyGitOwned,
    BackupSourceUnavailable,
    BackupSourceUnsupported,
    BackupSourcePlacementUnavailable,
    BackupSourceRevisionChanged,
    BackupDestinationPlacementUnavailable,
    BackupRetentionInvalid,
    ActorDeclined);

public union BackupCommandOutcome(BackupSaved, BackupCommandError);

/// <summary>The two keys of a Secret that open a bucket, by the names of the Secret and its keys.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BackupStorageCredentials(
    string Secret,
    string AccessKeyIdKey,
    string SecretAccessKeyKey
);
