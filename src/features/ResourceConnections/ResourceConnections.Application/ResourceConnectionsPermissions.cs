// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.ResourceConnections.Application;

public static class ResourceConnectionsPermissions
{
    public const string Namespace = "pole/resource-connections";

    /// <summary>Read connections and the endpoints a resource offers to them.</summary>
    public const string Read = Namespace + ".read";

    public const string Write = Namespace + ".write";
    public const string Delete = Namespace + ".delete";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
        ]);
}
