// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.ComputeProfiles.Application;

/// <summary>Platform administration needs no tenant permission; tenants only read the platform catalog.</summary>
public static class ComputeProfilesPermissions
{
    public const string Namespace = "pole/compute-profiles";

    /// <summary>Read the compute profiles a tenant can choose.</summary>
    public const string Read = Namespace + ".read";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [new TenantPermission(Read, TenantPermissionScope.AnyMember, TenantRole.Viewer)]);
}
