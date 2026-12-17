// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Core.Multitenancy;

public enum TenantRole
{
    Viewer = 0,
    Member = 1,
    Admin = 2,
    Owner = 3,
}

/// <summary>
///     The caller's verified membership in the active tenant. Platform administration grants none.
///     <see cref="Role" /> is the tenant-wide role, or null for a membership that covers only selected resource
///     groups: such a caller holds no Tenant-scoped permission, and its group roles come from
///     <see cref="IResourceGroupAccessResolver" />. Production memberships always carry a tenant role until
///     resource-group memberships exist (#141).
/// </summary>
public sealed record TenantContext(
    string TenantId,
    string TenantName,
    TenantRole? Role
);

public interface ITenantContextAccessor
{
    TenantContext? Current { get; set; }
}

public sealed class TenantContextAccessor : ITenantContextAccessor
{
    public TenantContext? Current { get; set; }
}
