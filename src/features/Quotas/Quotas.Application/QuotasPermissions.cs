// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Quotas.Application;

public static class QuotasPermissions
{
    public const string Namespace = "pole/quotas";

    /// <summary>The active tenant's quota usage and effective limits.</summary>
    public const string Read = Namespace + ".read";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.Tenant, TenantRole.Viewer),
        ]);
}
