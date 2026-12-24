// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.StorageProfiles.Contracts;

/// <summary>The profile that an approved plan accepted. A name that moved to another profile does not matter.</summary>
public sealed record AcceptedStorageProfile(
    string StorageProfileId
);

/// <summary>A profile that the caller names. The name can be guessed and does not have to be valid.</summary>
public sealed record NamedStorageProfile(
    string TechnicalName
);

public union StorageProfileChoice(AcceptedStorageProfile, NamedStorageProfile);

public sealed record ChooseStorageProfileRequest(
    StorageProfileChoice Choice,
    string DeploymentTargetId,
    string TenantId,
    ResourceTypeId ResourceType,
    int SizeGb
);

/// <summary>
///     The name is malformed or unknown, or its profile is disabled or closed to the tenant. It is one answer for all of
///     these, so guessing names reveals nothing about the profiles of other tenants.
/// </summary>
public sealed record NamedStorageProfileUnavailable(
    string TechnicalName
);

public union ChooseStorageProfileOutcome(
    ResolvedStorageProfile,
    NamedStorageProfileUnavailable,
    StorageProfileResolutionError);

/// <summary>Resolves the profile that a command chose for a new workload.</summary>
public delegate Task<ChooseStorageProfileOutcome> ChooseStorageProfile(
    ChooseStorageProfileRequest request,
    CancellationToken cancellationToken = default);
