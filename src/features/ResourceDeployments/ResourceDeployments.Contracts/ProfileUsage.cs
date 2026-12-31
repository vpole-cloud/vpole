// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>How much uses a compute or storage profile, over all tenants. Numbers only: whoever reads them may have no tenant access.</summary>
/// <param name="Resources">Every resource whose placement keeps the profile, so whatever prevents its deletion.</param>
/// <param name="Tenants">The tenants that own these resources.</param>
/// <param name="DeletedResources">Those of them that a user has deleted and vPole has not erased yet.</param>
public sealed record ProfileUsage(
    int Resources,
    int Tenants,
    int DeletedResources
);

public delegate Task<ProfileUsage> CountComputeProfileUsage(
    string computeProfileId,
    CancellationToken cancellationToken = default);

public delegate Task<ProfileUsage> CountStorageProfileUsage(
    string storageProfileId,
    CancellationToken cancellationToken = default);

/// <summary>
///     Registered by the owner of a resource type that keeps deleted resources for a while. Their placements look like
///     those of any other resource, so only the owner can tell them apart.
/// </summary>
public interface IDeletedResourceFinder
{
    ResourceTypeId ResourceType { get; }

    /// <summary>The deleted ones among these resources, which can belong to any tenant.</summary>
    Task<IReadOnlyCollection<string>> FindAsync(
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default);
}
