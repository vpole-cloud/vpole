// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Pole.Features.Realtime.Contracts;

public enum RealtimeScope
{
    /// <summary>
    ///     Tenant-wide data. A topic whose data needs a tenant-wide role, such as domains, names its read permission;
    ///     without one every current member may subscribe, such as to search or placement eligibility.
    /// </summary>
    Tenant,
    Platform,

    /// <summary>An authenticated subject's discovery data, independent of tenant membership.</summary>
    User,

    /// <summary>
    ///     Data owned by resource groups. Subscriptions and every delivered change are authorized with the topic's
    ///     resource-group read permission, against the recipient's current access in the change's group.
    /// </summary>
    ResourceGroup,
}

/// <summary>
///     Registered by the owner, never inferred from a resource-type switch. A <see cref="RealtimeScope.ResourceGroup" />
///     topic names its <see cref="ReadPermission" /> (a resource-group permission of its feature) and, when its
///     subscriptions address one resource, the resource type whose group locator authorizes that resource:
///     <see cref="ResourceType" /> for a type the feature owns or <see cref="ResourceTypeName" /> for another feature's
///     named type. Without a resource type, a subscription's resource ID only filters hints, like the query parameter of
///     the HTTP list it mirrors. A <see cref="RealtimeScope.Tenant" /> topic may name a Tenant-scoped permission; see
///     <see cref="TenantScoped" />. Create group topics with <see cref="GroupScoped(string, string)" /> and its overloads.
/// </summary>
public sealed record RealtimeTopic(
    string Name,
    RealtimeScope Scope,
    string? ReadPermission = null,
    Type? ResourceType = null,
    string? ResourceTypeName = null
)
{
    /// <summary>A tenant-wide topic for callers who hold the Tenant-scoped read permission.</summary>
    public static RealtimeTopic TenantScoped(string name, string readPermission) =>
        new(name, RealtimeScope.Tenant, readPermission);

    /// <summary>A group topic whose resource IDs filter list hints; subscriptions need the permission in some group.</summary>
    public static RealtimeTopic GroupScoped(string name, string readPermission) =>
        new(name, RealtimeScope.ResourceGroup, readPermission);

    /// <summary>A group topic whose per-resource subscriptions name a <typeparamref name="TResource" />.</summary>
    public static RealtimeTopic GroupScoped<TResource>(string name, string readPermission) => new(
        name,
        RealtimeScope.ResourceGroup,
        readPermission,
        typeof(TResource));

    /// <summary>A group topic whose per-resource subscriptions name a resource of a registered named type.</summary>
    public static RealtimeTopic GroupScoped(
        string name,
        string readPermission,
        string resourceTypeName) => new(
        name,
        RealtimeScope.ResourceGroup,
        readPermission,
        ResourceTypeName: resourceTypeName);

    /// <summary>Whether a subscription's resource ID addresses one resource that must be located and visible.</summary>
    public bool LocatesResources => ResourceType is not null || ResourceTypeName is not null;
}

/// <summary>
///     Only identifiers and versions; HTTP owns authoritative resource data. A change on a resource-group topic
///     carries the server-derived, immutable <see cref="ResourceGroupId" /> of its resource; one without a group reaches
///     only recipients whose read permission covers every group of the tenant. A resource that belongs to several
///     groups, such as a connection between resources of two groups, also names its other groups in
///     <see cref="AdditionalResourceGroupIds" />: the change reaches only recipients who hold the permission in every
///     one of them. They only authorize delivery on the server and are never sent to clients.
/// </summary>
public sealed record RealtimeChange(
    string Topic,
    string? TenantId = null,
    string? ResourceId = null,
    string? ResourceGroupId = null,
    long? Revision = null,
    long? Generation = null,
    long? ObservationVersion = null,
    [property: JsonIgnore] IReadOnlyList<string>? AdditionalResourceGroupIds = null
)
{
    public int Version => 1;
}

public delegate Task PublishRealtimeChange(RealtimeChange change, CancellationToken cancellationToken = default);

/// <summary>Invalidates public eligibility for subscribed tenants, without sharing platform IDs or data.</summary>
public delegate Task InvalidateRealtimeTenants(string topic, CancellationToken cancellationToken = default);

/// <summary>Best-effort aggregate diagnostics; never carries workspace or credential data.</summary>
public sealed record RealtimeClientLifecycleReport(
    int Reconnects,
    int Fallbacks
);
