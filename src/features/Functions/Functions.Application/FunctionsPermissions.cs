// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Functions.Application;

public static class FunctionsPermissions
{
    public const string Namespace = "pole/functions";
    public const string Read = Namespace + ".read";

    /// <summary>Create and change function apps and retry invocations.</summary>
    public const string Write = Namespace + ".write";

    public const string Delete = Namespace + ".delete";

    /// <summary>Read invocation history and its logs.</summary>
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
