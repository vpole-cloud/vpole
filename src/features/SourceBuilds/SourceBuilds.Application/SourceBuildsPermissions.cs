// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.SourceBuilds.Application;

/// <summary>Build configurations and their builds follow the WebService they build for.</summary>
public static class SourceBuildsPermissions
{
    public const string Namespace = "pole/source-builds";
    public const string Read = Namespace + ".read";

    /// <summary>Create and change build configurations and start builds.</summary>
    public const string Write = Namespace + ".write";

    public const string Delete = Namespace + ".delete";
    public const string LogsRead = Namespace + ".logs.read";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(LogsRead, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
        ]);
}
