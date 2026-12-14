// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.GitProviders.Application;

public static class GitProvidersPermissions
{
    public const string Namespace = "pole/git-providers";

    /// <summary>Read provider connections, provider repositories and branches, source repositories and analyses.</summary>
    public const string Read = Namespace + ".read";

    /// <summary>Install provider connections, delete them, and link or delete source repositories.</summary>
    public const string Manage = Namespace + ".manage";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.Tenant, TenantRole.Viewer),
            new TenantPermission(Manage, TenantPermissionScope.Tenant, TenantRole.Admin),
        ]);
}
