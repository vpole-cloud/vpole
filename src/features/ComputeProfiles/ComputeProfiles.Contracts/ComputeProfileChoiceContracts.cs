// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.ComputeProfiles.Contracts;

/// <summary>The profile that an approved plan accepted. A name that moved to another profile does not matter.</summary>
public sealed record AcceptedComputeProfile(
    string ComputeProfileId
);

/// <summary>A profile that the caller names. The name can be guessed and does not have to be valid.</summary>
public sealed record NamedComputeProfile(
    string TechnicalName
);

public sealed record DefaultComputeProfile;

public union ComputeProfileChoice(
    AcceptedComputeProfile,
    NamedComputeProfile,
    DefaultComputeProfile);

public sealed record ChooseComputeProfileRequest(
    ComputeProfileChoice Choice,
    string DeploymentTargetId,
    string TenantId,
    ResourceTypeId ResourceType
);

/// <summary>
///     The name is malformed or unknown, or its profile is disabled or closed to the tenant or the resource type. It is
///     one answer for all of these, so guessing names reveals nothing about the profiles of other tenants.
/// </summary>
public sealed record NamedComputeProfileUnavailable(
    string TechnicalName
);

public union ChooseComputeProfileOutcome(
    ResolvedComputeProfile,
    NamedComputeProfileUnavailable,
    ComputeProfileResolutionError);

/// <summary>Resolves the profile that a command chose for a new workload.</summary>
public delegate Task<ChooseComputeProfileOutcome> ChooseComputeProfile(
    ChooseComputeProfileRequest request,
    CancellationToken cancellationToken = default);

/// <summary>The workload goes on using the profile it already has.</summary>
public sealed record ComputeProfileKept;

public union ChangeComputeProfileOutcome(
    ComputeProfileKept,
    ResolvedComputeProfile,
    NamedComputeProfileUnavailable,
    ComputeProfileResolutionError);

/// <summary>
///     Resolves the profile that a command chose for a workload that already uses one. Here the default choice means the
///     current profile, not the platform's default. The current profile is kept even when it is disabled or closed now.
/// </summary>
public delegate Task<ChangeComputeProfileOutcome> ChangeComputeProfile(
    string currentComputeProfileId,
    ChooseComputeProfileRequest request,
    CancellationToken cancellationToken = default);
