// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>How much uses a compute profile, over all tenants. Numbers only: whoever reads them may have no tenant access.</summary>
/// <param name="Resources">Every resource whose placement keeps the profile, so whatever prevents its deletion.</param>
/// <param name="Tenants">The tenants that own these resources.</param>
/// <param name="DeletedResources">Those of them that a user has deleted and vPole has not erased yet.</param>
public sealed record ComputeProfileUsage(
    int Resources,
    int Tenants,
    int DeletedResources
);

public delegate Task<ComputeProfileUsage> CountComputeProfileUsage(
    string computeProfileId,
    CancellationToken cancellationToken = default);
