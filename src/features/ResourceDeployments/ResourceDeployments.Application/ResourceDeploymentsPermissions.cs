// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application;

public static class ResourceDeploymentsPermissions
{
    public const string Namespace = "pole/resource-deployments";

    /// <summary>Read deployment sets, operations, observations and diagnostics.</summary>
    public const string Read = ResourceDeploymentReadPermission.Id;

    /// <summary>Retry or otherwise change a deployment on a user's request.</summary>
    public const string Write = Namespace + ".write";

    /// <summary>Read the runtime logs of deployed workloads.</summary>
    public const string LogsRead = Namespace + ".logs.read";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(LogsRead, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
        ]);
}
