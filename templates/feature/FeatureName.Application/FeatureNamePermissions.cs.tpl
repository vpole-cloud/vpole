// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.FeatureName.Application;

/// <summary>The tenant permissions this feature owns. Built-in roles receive them from their default role.</summary>
public static class FeatureNamePermissions
{
    public const string Namespace = "pole/feature-route";

    /// <summary>Read resources.</summary>
    public const string Read = Namespace + ".read";

    /// <summary>Create and change resources.</summary>
    public const string Write = Namespace + ".write";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.Tenant, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.Tenant, TenantRole.Member),
        ]);
}
