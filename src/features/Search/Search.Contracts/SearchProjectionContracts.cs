// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Search.Contracts;

/// <summary>
///     A searchable resource type a provider registers. <paramref name="ReadPermission" /> is the provider's own
///     resource-group-scoped read permission: a caller sees a document of this type only in the groups whose role
///     grants it, and a document without a group only when it is granted in every group.
/// </summary>
public sealed record SearchSourceType(
    ResourceTypeId ResourceTypeId,
    string ApiName,
    int SortOrder,
    string ReadPermission
);

public sealed record SearchProjectionIdentity(
    string TenantId,
    ResourceTypeId ResourceTypeId,
    string SourceId
);

public enum SearchProjectionFieldType
{
    SourceId = 0,
    Name = 1,
    Tag = 2,
    Domain = 3,
    Image = 4,
    ResourceGroupName = 5,
    StorageClassName = 6,
    ResourceName = 7,
    Username = 8,
    GroupId = 9,
}

public sealed record SearchProjectionField(
    SearchProjectionFieldType Type,
    string Value
);

public sealed record SearchProjectionSnapshot(
    SearchProjectionIdentity Identity,
    string Title,
    string? ResourceGroupId,
    string? ResourceGroupName,
    IReadOnlyCollection<SearchProjectionField> Fields,
    long ResourceRevision
);

public sealed record SearchOperationalStatusSnapshot(
    long ResourceRevision,
    long ObservedGeneration,
    string Status,
    string? FailureCode,
    DateTime EventOccurredAtUtc
);

public delegate Task CreateSearchProjection(
    SearchProjectionSnapshot snapshot,
    CancellationToken cancellationToken = default);

public delegate Task UpdateSearchProjection(
    SearchProjectionSnapshot snapshot,
    CancellationToken cancellationToken = default);

public delegate Task DeleteSearchProjection(
    SearchProjectionIdentity identity,
    long resourceRevision,
    CancellationToken cancellationToken = default);

public delegate Task UpdateSearchOperationalStatus(
    SearchProjectionIdentity identity,
    SearchOperationalStatusSnapshot status,
    CancellationToken cancellationToken = default);

public delegate SearchSourceType? ResolveSearchSourceType(ResourceTypeId resourceTypeId);
