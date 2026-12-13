// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.SeaweedFS.Application;

public static class SeaweedFSPermissions
{
    public const string Namespace = "pole/seaweedfs";
    public const string Read = Namespace + ".read";

    /// <summary>Create, change and restore services and their buckets.</summary>
    public const string Write = Namespace + ".write";

    /// <summary>Delete a service or one of its buckets.</summary>
    public const string Delete = Namespace + ".delete";

    /// <summary>Reveal the service administrator key or a bucket credential.</summary>
    public const string CredentialsRead = Namespace + ".credentials.read";

    /// <summary>Issue a new bucket credential version.</summary>
    public const string CredentialsRotate = Namespace + ".credentials.rotate";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(CredentialsRead, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
            new TenantPermission(CredentialsRotate, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
        ]);
}
