// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.WebServices.Application;

public static class WebServicesPermissions
{
    public const string Namespace = "pole/web-services";
    public const string Read = Namespace + ".read";

    /// <summary>Create, change and deploy, including image-tag updates by a signed-in user.</summary>
    public const string Write = Namespace + ".write";

    public const string Delete = Namespace + ".delete";

    /// <summary>Create or revoke CI deployment tokens.</summary>
    public const string DeploymentTokensManage = Namespace + ".deployment-tokens.manage";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(DeploymentTokensManage, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
        ]);
}
