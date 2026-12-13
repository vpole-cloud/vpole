// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Secrets.Application;

public static class SecretsPermissions
{
    public const string Namespace = "pole/secrets";
    public const string Read = Namespace + ".read";

    /// <summary>Create, rotate, bind and detach ordinary Secrets.</summary>
    public const string Write = Namespace + ".write";

    public const string Delete = Namespace + ".delete";

    /// <summary>
    ///     Bind a provider-managed credential, such as a PostgreSQL administrator Secret, to another consumer.
    ///     The consumer could otherwise read the credential through its workload.
    /// </summary>
    public const string ManagedBindingsWrite = Namespace + ".managed-bindings.write";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(ManagedBindingsWrite, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
        ]);
}
