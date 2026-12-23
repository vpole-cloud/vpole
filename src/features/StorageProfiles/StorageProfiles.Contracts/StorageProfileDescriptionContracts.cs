// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Primitives;

namespace Pole.Features.StorageProfiles.Contracts;

/// <summary>What a profile offers, without its policy or target mappings.</summary>
public sealed record StorageProfileDescription(
    string StorageProfileId,
    string DisplayName,
    StorageMediaType MediaType,
    StoragePerformanceTier PerformanceTier
);

/// <summary>
///     Describes a profile that a placement of the caller already uses, whether or not a new placement may select it.
/// </summary>
public delegate Task<StorageProfileDescription?> DescribeStorageProfile(
    string storageProfileId,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);
