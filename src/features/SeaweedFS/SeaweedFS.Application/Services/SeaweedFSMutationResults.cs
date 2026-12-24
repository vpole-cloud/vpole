// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.SeaweedFS.Application.Common;

namespace Pole.Features.SeaweedFS.Application.Services;

public sealed record SeaweedFSNotFound;

public sealed record SeaweedFSConflict(
    string Code
)
{
    public static SeaweedFSConflict Revision { get; } = new("revision-conflict");
    public static SeaweedFSConflict Lifecycle { get; } = new("lifecycle-conflict");
    public static SeaweedFSConflict RestoreUnavailable { get; } = new("restore-unavailable");
    public static SeaweedFSConflict PlacementUnavailable { get; } = new("placement-unavailable");
    public static SeaweedFSConflict RegistrationUnavailable { get; } = new("registration-unavailable");

    /// <summary>The placement moved after it was read. The reconciler does that too, so the change is repeated.</summary>
    public static SeaweedFSConflict DeploymentChanged { get; } = new("deployment-changed");
    public static SeaweedFSConflict BucketNameTaken { get; } = new("bucket-name-conflict");
    public static SeaweedFSConflict GitOwned { get; } = new("git-owned-configuration");
}

public sealed record SeaweedFSCredentialFailure;

/// <summary>Outcome of an operation on the instance itself.</summary>
public union SeaweedFSServiceMutationOutcome(
    SeaweedFSServiceDto,
    SeaweedFSNotFound,
    SeaweedFSConflict);

/// <summary>Outcome of a bucket lifecycle operation that does not touch credentials.</summary>
public union SeaweedFSBucketLifecycleOutcome(
    SeaweedFSBucketDto,
    SeaweedFSNotFound,
    SeaweedFSConflict);

/// <summary>Outcome of a bucket operation that issues a new credential version.</summary>
public union SeaweedFSBucketCredentialOutcome(
    SeaweedFSBucketDto,
    SeaweedFSNotFound,
    SeaweedFSConflict,
    SeaweedFSCredentialFailure);

public sealed class SeaweedFSSettings
{
    public TimeSpan DeletionRetention { get; set; }

    /// <summary>How long an instance purge waits for native bucket cleanup before forced removal.</summary>
    public TimeSpan NativeCleanupTimeout { get; set; } = TimeSpan.FromHours(1);
}
