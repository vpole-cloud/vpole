// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

public sealed record PlacementRequest(
    string? IsolationScopeId
);

public sealed record ResourceDeploymentEndpointDto(
    string Kind,
    string Host,
    int Port,
    string Scheme
)
{
    public static ResourceDeploymentEndpointDto Create(
        string kind,
        string host,
        int port,
        string scheme)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new ArgumentException("Endpoint kind is required.", nameof(kind));
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Endpoint host is required.", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Endpoint port is invalid.");
        if (string.IsNullOrWhiteSpace(scheme))
            throw new ArgumentException("Endpoint scheme is required.", nameof(scheme));

        return new ResourceDeploymentEndpointDto(kind.Trim(), host.Trim(), port, scheme.Trim().ToLowerInvariant());
    }
}

public sealed record ComputeProfileReference(
    string ComputeProfileId
);

public sealed record ComputeResourceValuesDto(
    long CpuMillis,
    long MemoryMi
);

public sealed record ComputeExtendedResourceDto(
    string Name,
    long Quantity
);

public sealed record ComputeConfigurationSummaryDto(
    ComputeProfileReference Profile,
    string DisplayName,
    ComputeResourceValuesDto Requests,
    ComputeResourceValuesDto Limits,
    ImmutableList<ComputeExtendedResourceDto> ExtendedResources
);

public sealed record CurrentResourceDeploymentComputeDto(
    string DeploymentTargetId,
    ComputeConfigurationSummaryDto Compute
);

/// <summary>
///     The tenant-facing state of one placement. While Pole repeats a failed operation by itself,
///     <paramref name="FailedAttempts" /> is above zero in every state: failed, waiting for the next attempt and
///     running it. It starts again at zero after a success, and when a new generation starts its first attempt.
///     <paramref name="Retryable" /> is true while the failed operation can also be retried by hand.
///     <paramref name="RetryNotBeforeUtc" /> is set only when Pole will retry; a final failure has no time.
///     <paramref name="DeploymentTargetId" /> is for other features only and never leaves the server.
/// </summary>
[method: JsonConstructor]
public sealed record PlacementSummaryDto(
    string DeploymentId,
    string IsolationScopeId,
    string RuntimeCellId,
    [property: JsonIgnore] string DeploymentTargetId,
    long DesiredGeneration,
    long ObservedGeneration,
    ResourceDeploymentStatus Status,
    string? FailureCode,
    ComputeConfigurationSummaryDto Compute,
    ImmutableList<ResourceDeploymentEndpointDto> Endpoints,
    long ResourceRevision,
    int FixedReplicas,
    ResourceDeploymentIngressConfiguration? Ingress,
    long DeploymentRevision,
    ResourceDeploymentDesiredOperation DesiredOperation,
    ResourceDeploymentIsolationDto Isolation,
    int FailedAttempts,
    bool Retryable,
    DateTime? RetryNotBeforeUtc
);

/// <summary>
///     How far the configuration of a resource reached its cluster, without where it runs. The fields mean the same as in
///     <see cref="PlacementSummaryDto" />.
/// </summary>
public sealed record ResourceDeploymentStateDto(
    string DeploymentId,
    long DeploymentRevision,
    string IsolationScopeId,
    ResourceDeploymentDesiredOperation DesiredOperation,
    ResourceDeploymentStatus Status,
    string? FailureCode,
    long DesiredGeneration,
    long ObservedGeneration,
    int FailedAttempts,
    bool Retryable,
    DateTime? RetryNotBeforeUtc
);

public sealed record ResourceDeploymentIsolationDto(
    string Enforcement,
    string Readiness,
    string Reason,
    DateTime? LastCheckedAtUtc
);

public sealed record ResourceDeploymentDto(
    string Id,
    string ResourceType,
    string ResourceId,
    string ResourceGroupId,
    PlacementSummaryDto Placement,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
);

/// <summary>
///     Internal workload-runtime projection for resolving a persisted physical placement.
///     Kubernetes namespaces are deliberately kept out of tenant-facing placement summaries.
///     <paramref name="ServesAppliedGeneration" /> stays true while an already applied generation is only being
///     verified, when <see cref="Status" /> is briefly pending or reconciling.
///     <paramref name="KeepsServingWithoutAnswer" /> means that the deployment failed, or waits for its runtime cell, only
///     because the cluster did not answer. What already runs may take traffic, but nothing may be started or stopped.
/// </summary>
public sealed record ResourceDeploymentRuntimePlacementDto(
    string DeploymentId,
    string ResourceId,
    string RuntimeCellId,
    string DeploymentTargetId,
    string KubernetesNamespace,
    long DeploymentRevision,
    long DesiredGeneration,
    ResourceDeploymentComputeConfiguration Compute,
    ResourceDeploymentStatus Status,
    ResourceDeploymentDesiredOperation DesiredOperation,
    string IsolationScopeId,
    bool ServesAppliedGeneration,
    bool KeepsServingWithoutAnswer = false
);

public sealed record ResourceGroupHasUnfinishedDeployments(
    string ResourceGroupId
);

public sealed record IsolationScopeHasUnfinishedDeployments(
    string ResourceGroupId,
    string IsolationScopeId
);

public sealed record ComputeProfileReferencedByResourceDeployment(
    string ComputeProfileId
);

public sealed record StorageProfileReferencedByResourceDeployment(
    string StorageProfileId
);

public sealed record EnsureComputeProfileTargetsUnreferencedRequest(
    string ComputeProfileId,
    IReadOnlyCollection<string> DeploymentTargetIds
);

public sealed record EnsureStorageProfileTargetsUnreferencedRequest(
    string StorageProfileId,
    IReadOnlyCollection<string> DeploymentTargetIds
);

/// <summary>Placements use the storage profile on these deployment targets.</summary>
public sealed record StorageProfileTargetsReferenced(
    string StorageProfileId,
    IReadOnlyList<string> DeploymentTargetIds
);

/// <summary>Placements use the compute profile on these deployment targets.</summary>
public sealed record ComputeProfileTargetsReferenced(
    string ComputeProfileId,
    IReadOnlyList<string> DeploymentTargetIds
);

public sealed record CurrentResourceDeploymentComputeNotFound(
    string ResourceId
);

public sealed record CurrentResourceDeploymentComputeCardinalityConflict(
    string ResourceId
);

public union LoadCurrentResourceDeploymentComputeError(
    CurrentResourceDeploymentComputeNotFound,
    CurrentResourceDeploymentComputeCardinalityConflict);

public union LoadCurrentResourceDeploymentComputeOutcome(
    CurrentResourceDeploymentComputeDto,
    LoadCurrentResourceDeploymentComputeError);

public sealed record ResourceGroupDeploymentsSettled;

public union EnsureResourceGroupDeploymentsSettledOutcome(
    ResourceGroupDeploymentsSettled,
    ResourceGroupHasUnfinishedDeployments);

public sealed record IsolationScopeDeploymentsSettled;

public union EnsureIsolationScopeDeploymentsSettledOutcome(
    IsolationScopeDeploymentsSettled,
    IsolationScopeHasUnfinishedDeployments);

public sealed record ComputeProfileUnreferenced;

public union EnsureComputeProfileUnreferencedOutcome(
    ComputeProfileUnreferenced,
    ComputeProfileReferencedByResourceDeployment);

public sealed record StorageProfileUnreferenced;

public union EnsureStorageProfileUnreferencedOutcome(
    StorageProfileUnreferenced,
    StorageProfileReferencedByResourceDeployment);

public sealed record ComputeProfileTargetsUnreferenced;

public union EnsureComputeProfileTargetsUnreferencedOutcome(
    ComputeProfileTargetsUnreferenced,
    ComputeProfileTargetsReferenced);

public sealed record StorageProfileTargetsUnreferenced;

public union EnsureStorageProfileTargetsUnreferencedOutcome(
    StorageProfileTargetsUnreferenced,
    StorageProfileTargetsReferenced);

public delegate Task<EnsureResourceGroupDeploymentsSettledOutcome> EnsureNoUnfinishedResourceGroupDeployments(
    EnsureNoUnfinishedResourceGroupDeploymentsRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

public delegate Task<EnsureIsolationScopeDeploymentsSettledOutcome> EnsureNoUnfinishedIsolationScopeDeployments(
    EnsureNoUnfinishedIsolationScopeDeploymentsRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>
///     Checks that no placement uses the compute profile. The caller's transaction must also delete the profile
///     document: a placement that newly selects the profile fences it, so the two conflict.
/// </summary>
public delegate Task<EnsureComputeProfileUnreferencedOutcome> EnsureComputeProfileUnreferenced(
    string computeProfileId,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>The storage counterpart of <see cref="EnsureComputeProfileUnreferenced" />.</summary>
public delegate Task<EnsureStorageProfileUnreferencedOutcome> EnsureStorageProfileUnreferenced(
    string storageProfileId,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>
///     Checks that no placement uses the compute profile on the given deployment targets. The caller's transaction must
///     also write the profile document: a placement that newly selects the profile fences it, so the two conflict.
/// </summary>
public delegate Task<EnsureComputeProfileTargetsUnreferencedOutcome> EnsureComputeProfileTargetsUnreferenced(
    EnsureComputeProfileTargetsUnreferencedRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>The storage counterpart of <see cref="EnsureComputeProfileTargetsUnreferenced" />.</summary>
public delegate Task<EnsureStorageProfileTargetsUnreferencedOutcome> EnsureStorageProfileTargetsUnreferenced(
    EnsureStorageProfileTargetsUnreferencedRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

public delegate Task<PlacementSummaryDto?> LoadResourceDeployment(
    LoadResourceDeploymentRequest request,
    CancellationToken cancellationToken = default);

public delegate Task<IReadOnlyDictionary<string, PlacementSummaryDto>> LoadResourceDeployments(
    LoadResourceDeploymentsRequest request,
    CancellationToken cancellationToken = default);

/// <summary>
///     The deployment states of resources of one type, by resource ID, in one query. A resource with no deployment or
///     with several is left out. The caller checks <see cref="ResourceDeploymentReadPermission" />.
/// </summary>
public delegate Task<IReadOnlyDictionary<string, ResourceDeploymentStateDto>> LoadResourceDeploymentStates(
    LoadResourceDeploymentsRequest request,
    CancellationToken cancellationToken = default);

public delegate Task<LoadCurrentResourceDeploymentComputeOutcome> LoadCurrentResourceDeploymentCompute(
    LoadCurrentResourceDeploymentComputeRequest request,
    CancellationToken cancellationToken = default);

public delegate Task<IReadOnlyList<PlacementSummaryDto>> LoadResourceDeploymentSet(
    LoadResourceDeploymentSetRequest request,
    CancellationToken cancellationToken = default);

// Internal server-resolved identity for policy construction. This is never a
// tenant-facing placement summary or caller-provided selector.
public sealed record ResourceDeploymentConnectionPlacement(
    string DeploymentId,
    string DeploymentTargetId,
    string RuntimeCellId,
    string KubernetesNamespace,
    bool DeletionRequested
);

public delegate Task<IReadOnlyList<ResourceDeploymentConnectionPlacement>> LoadResourceDeploymentConnectionPlacements(
    LoadResourceDeploymentConnectionPlacementsRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

public delegate Task<PlacementSummaryDto?> LoadExactResourceDeployment(
    LoadExactResourceDeploymentRequest request,
    CancellationToken cancellationToken = default);

public delegate Task<ResourceDeploymentRuntimePlacementDto?> LoadExactResourceDeploymentRuntimePlacement(
    LoadExactResourceDeploymentRuntimePlacementRequest request,
    CancellationToken cancellationToken = default);

public delegate Task<IReadOnlyList<ResourceDeploymentRuntimePlacementDto>> LoadResourceDeploymentRuntimePlacements(
    LoadResourceDeploymentRuntimePlacementsRequest request,
    CancellationToken cancellationToken = default);

public delegate Task<IReadOnlyList<string>> LoadResourceDeploymentTargetIds(
    ResourceTypeId resourceType,
    CancellationToken cancellationToken = default);

public delegate Task<IReadOnlyDictionary<string, IReadOnlyList<PlacementSummaryDto>>> LoadResourceDeploymentSets(
    LoadResourceDeploymentSetsRequest request,
    CancellationToken cancellationToken = default);

public sealed record EnsureNoUnfinishedResourceGroupDeploymentsRequest(
    string TenantId,
    string ResourceGroupId
);

public sealed record EnsureNoUnfinishedIsolationScopeDeploymentsRequest(
    string TenantId,
    string ResourceGroupId,
    string IsolationScopeId
);

public sealed record LoadResourceDeploymentRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record LoadResourceDeploymentsRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    IReadOnlyCollection<string> ResourceIds
);

public sealed record LoadCurrentResourceDeploymentComputeRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record LoadResourceDeploymentSetRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record LoadResourceDeploymentConnectionPlacementsRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record LoadExactResourceDeploymentRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    string DeploymentId
);

public sealed record LoadExactResourceDeploymentRuntimePlacementRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    string DeploymentId
);

public sealed record LoadResourceDeploymentRuntimePlacementsRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    IReadOnlyCollection<string> ResourceIds
);

public sealed record LoadResourceDeploymentSetsRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    IReadOnlyCollection<string> ResourceIds
);
