// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.DeploymentTargets.Application;

/// <summary>Platform administration needs no tenant permission; tenants only read the platform catalog.</summary>
public static class DeploymentTargetsPermissions
{
    public const string Namespace = "pole/deployment-targets";

    /// <summary>Read the deployment targets available to a tenant.</summary>
    public const string Read = Namespace + ".read";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [new TenantPermission(Read, TenantPermissionScope.AnyMember, TenantRole.Viewer)]);
}
