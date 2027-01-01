// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.ResourceGroups.Contracts;

public sealed record ResourceRegistrationDescriptor(
    ResourceTypeId ResourceTypeId,
    string ResourceId,
    string DisplayName
);

/// <param name="KeptUntilUtc">
///     Until when the data of the deleted resource is kept, or null. Only the reads set it: a deletion must not change
///     what an approved plan compares.
/// </param>
public sealed record RegisteredResource(
    string RegistrationId,
    string TenantId,
    string ResourceGroupId,
    ResourceTypeId ResourceTypeId,
    string ResourceId,
    string DisplayName,
    string? OwningPluginId,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? KeptUntilUtc = null
);

public sealed record ResourceRegistrationResourceGroupNotFound(
    string ResourceGroupId
);

public sealed record ResourceRegistrationResourceGroupDeleting(
    string ResourceGroupId
);

public sealed record ResourceRegistrationIdentityConflict(
    ResourceTypeId ResourceTypeId,
    string ResourceId
);

public sealed record ResourceRegistrationNotFound(
    ResourceTypeId ResourceTypeId,
    string ResourceId
);

public union ResourceRegistrationMutationError(
    ResourceRegistrationResourceGroupNotFound,
    ResourceRegistrationResourceGroupDeleting,
    ResourceRegistrationIdentityConflict,
    ResourceRegistrationNotFound);

public union ResourceRegistrationOutcome(RegisteredResource, ResourceRegistrationMutationError);

public sealed record ResourceUnregistered;

public union ResourceUnregistrationOutcome(ResourceUnregistered, ResourceRegistrationMutationError);

public interface IResourceRegistrar
{
    Task<ResourceRegistrationOutcome> RegisterAsync(
        RegisterResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default);

    Task<ResourceRegistrationOutcome> UpdateAsync(
        UpdateRegisteredResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default);

    Task<ResourceUnregistrationOutcome> UnregisterAsync(
        UnregisterResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default);
}

// Acquires a write on the tenant's resource registration in the caller's Mongo
// transaction, so a connection can resolve placements against a stable owner.
public delegate Task<RegisteredResource?> FenceRegisteredResource(
    FenceRegisteredResourceRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>
///     Records that the owner deleted or restored a resource, in the owner's transaction, for the lists of a group and the
///     usage number of a compute profile. It advances no fence, so an approved plan stays current, and it refuses nothing.
/// </summary>
public delegate Task RecordResourceRetention(
    RecordResourceRetentionRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>Tenant-scoped advisory identity read. Does not acquire a mutation fence.</summary>
public delegate Task<RegisteredResource?> LoadRegisteredResource(
    LoadRegisteredResourceRequest request,
    CancellationToken cancellationToken = default);

/// <summary>Tenant-scoped advisory identity read of several resources; one that is not registered is left out.</summary>
public delegate Task<IReadOnlyList<RegisteredResource>> LoadRegisteredResources(
    LoadRegisteredResourcesRequest request,
    CancellationToken cancellationToken = default);

/// <summary>Tenant-scoped advisory identity read of every resource in the groups.</summary>
public delegate Task<IReadOnlyList<RegisteredResource>> LoadRegisteredResourcesOfGroups(
    LoadRegisteredResourcesOfGroupsRequest request,
    CancellationToken cancellationToken = default);

public sealed record RegisterResourceRequest(
    string TenantId,
    string ResourceGroupId,
    ResourceRegistrationDescriptor Resource
);

public sealed record UpdateRegisteredResourceRequest(
    string TenantId,
    string ResourceGroupId,
    ResourceRegistrationDescriptor Resource
);

public sealed record UnregisterResourceRequest(
    string TenantId,
    string ResourceGroupId,
    ResourceTypeId ResourceTypeId,
    string ResourceId
);

public sealed record FenceRegisteredResourceRequest(
    string TenantId,
    ResourceTypeId ResourceTypeId,
    string ResourceId
);

/// <param name="KeptUntilUtc">Until when the data of the deleted resource is kept, or null after a restore.</param>
public sealed record RecordResourceRetentionRequest(
    string TenantId,
    ResourceTypeId ResourceTypeId,
    string ResourceId,
    DateTime? KeptUntilUtc
);

public sealed record LoadRegisteredResourceRequest(
    string TenantId,
    ResourceTypeId ResourceTypeId,
    string ResourceId
);

public sealed record RegisteredResourceIdentity(
    ResourceTypeId ResourceTypeId,
    string ResourceId
);

public sealed record LoadRegisteredResourcesRequest(
    string TenantId,
    IReadOnlyCollection<RegisteredResourceIdentity> Resources
);

public sealed record LoadRegisteredResourcesOfGroupsRequest(
    string TenantId,
    IReadOnlyCollection<string> ResourceGroupIds
);

public sealed record ResourceRegistrationPlanningSnapshot(
    RegisteredResource Resource,
    long ReferenceFence
);

public sealed record ResourceRegistrationSnapshotFenced;

public sealed record ResourceRegistrationSnapshotChanged;

public union FenceResourceRegistrationSnapshotOutcome(
    ResourceRegistrationSnapshotFenced,
    ResourceRegistrationSnapshotChanged);

public delegate Task<ResourceRegistrationPlanningSnapshot?> LoadResourceRegistrationPlanningSnapshot(
    LoadRegisteredResourceRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

public delegate Task<FenceResourceRegistrationSnapshotOutcome> FenceResourceRegistrationPlanningSnapshot(
    ResourceRegistrationPlanningSnapshot snapshot,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
