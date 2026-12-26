// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Primitives;
using Pole.Workloads;

namespace Pole.Features.StorageProfiles.Contracts;

public sealed record ResolvedStorageProfile(
    string ProfileId,
    string DeploymentTargetId,
    string DisplayName,
    string StorageClassName,
    StorageMediaType MediaType,
    StoragePerformanceTier PerformanceTier
);

public sealed record ResolvedStorageProfileDto(
    string ProfileId,
    string DeploymentTargetId,
    string DisplayName,
    string StorageClassName,
    string MediaType,
    string PerformanceTier
);

public static class ResolvedStorageProfileExtensions
{
    public static ResolvedStorageProfileDto ToDto(this ResolvedStorageProfile profile) => new(
        profile.ProfileId,
        profile.DeploymentTargetId,
        profile.DisplayName,
        profile.StorageClassName,
        profile.MediaType.ToString(),
        profile.PerformanceTier.ToString());
}

public sealed record StorageProfileResolutionRequest(
    string StorageProfileId,
    string DeploymentTargetId,
    string TenantId,
    ResourceTypeId ResourceType,
    int SizeGb
);

public sealed record StorageProfileNotFound(
    string StorageProfileId
);

public sealed record StorageProfileDisabled(
    string StorageProfileId
);

public sealed record StorageProfileTenantAccessDenied(
    string StorageProfileId,
    string TenantId
);

public sealed record StorageProfileResourceTypeNotAllowed(
    string StorageProfileId,
    ResourceTypeId ResourceType
);

public sealed record StorageProfileSizeNotAllowed(
    string StorageProfileId,
    int SizeGb
);

public sealed record StorageProfileDeploymentTargetNotConfigured(
    string StorageProfileId,
    string DeploymentTargetId
);

public sealed record StorageProfileStorageClassUnavailable(
    string StorageProfileId,
    string DeploymentTargetId,
    string StorageClassName
);

/// <summary>
///     The configured deployment target cannot currently be queried for storage
///     classes. Provider details are deliberately not exposed at this boundary.
/// </summary>
public sealed record StorageProfileDiscoveryUnavailable(
    string DeploymentTargetId
);

public union StorageProfileResolutionError(
    StorageProfileNotFound,
    StorageProfileDisabled,
    StorageProfileTenantAccessDenied,
    StorageProfileResourceTypeNotAllowed,
    StorageProfileSizeNotAllowed,
    StorageProfileDeploymentTargetNotConfigured,
    StorageProfileStorageClassUnavailable,
    StorageProfileDiscoveryUnavailable);

public static class StorageProfileResolutionErrorExtensions
{
    /// <summary>
    ///     Whether the refused profile may be closed to the tenant. A caller that chose it by name, which can be guessed,
    ///     must then get the answer for a missing profile.
    /// </summary>
    public static bool ConcernsHiddenProfile(this StorageProfileResolutionError error) => error switch
    {
        StorageProfileNotFound or StorageProfileDisabled or StorageProfileTenantAccessDenied => true,
        StorageProfileResourceTypeNotAllowed
            or StorageProfileSizeNotAllowed
            or StorageProfileDeploymentTargetNotConfigured
            or StorageProfileStorageClassUnavailable
            or StorageProfileDiscoveryUnavailable => false,
    };
}

/// <summary>
///     Resolves a storage profile into the immutable storage-class snapshot used by
///     a workload deployment. Structural request violations throw; expected
///     availability and policy decisions are represented by the closed error union.
/// </summary>
public delegate Task<ResolveStorageProfileOutcome> ResolveStorageProfile(
    StorageProfileResolutionRequest request,
    CancellationToken cancellationToken = default);

public sealed record StorageProfileSizeAllowed;

public union CheckStorageProfileSizeOutcome(StorageProfileSizeAllowed, StorageProfileResolutionError);

/// <summary>
///     Checks only the current size limits of a profile that a workload already uses. A volume may grow after its profile
///     is disabled or closed to the tenant, because the workload does not select the profile again.
/// </summary>
public delegate Task<CheckStorageProfileSizeOutcome> CheckStorageProfileSize(
    string storageProfileId,
    int sizeGb,
    CancellationToken cancellationToken = default);

public sealed record StorageProfileResolutionFenceRequest(
    StorageProfileResolutionRequest Selection,
    string StorageClassName
);

public sealed record StorageProfileResolutionFenceRejected(
    string StorageProfileId
);

/// <summary>
///     Repeats the policy check of a selected profile and locks it inside the caller's MongoDB transaction. The profile
///     must still map the deployment target to the storage class that the caller resolved.
/// </summary>
public delegate Task<FenceStorageProfileResolutionOutcome> FenceStorageProfileResolution(
    StorageProfileResolutionFenceRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

public static class PoleStorageLabels
{
    public const string TenantId = "vpole.cloud/tenant-id";
    public const string ResourceGroupId = "vpole.cloud/resource-group-id";
    public const string ResourceType = "vpole.cloud/resource-type";
    public const string ResourceId = "vpole.cloud/resource-id";
    public const string ResourceName = "vpole.cloud/resource-name";
}

public union ResolveStorageProfileOutcome(ResolvedStorageProfile, StorageProfileResolutionError);

public sealed record StorageProfileResolutionFenced;

public union FenceStorageProfileResolutionOutcome(
    StorageProfileResolutionFenced,
    StorageProfileResolutionFenceRejected);
