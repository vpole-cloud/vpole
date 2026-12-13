// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Contracts;

namespace Pole.Features.Audit.Application.Reads;

/// <summary>
///     Why a read was refused. A missing <paramref name="MinimumRole" /> means the reader is not a member of
///     the tenant. Platform administrators need a membership too: the tenant context grants them Owner,
///     which must not open audit history.
/// </summary>
public sealed record AuditReadDenied(
    TenantRole? MinimumRole
);

internal static class AuditReaders
{
    /// <summary>The reader's current membership role, or null when the reader is not a member.</summary>
    public static async Task<TenantMembershipRole?> RoleAsync(
        LoadTenantMember loadTenantMember,
        string tenantId,
        string userId,
        CancellationToken ct) =>
        await loadTenantMember(new LoadTenantMemberRequest(tenantId, userId), cancellationToken: ct) switch
        {
            TenantMemberSnapshot member => member.Role,
            TenantMemberMissing => null,
        };

    public static bool SeesAdministratorRecords(TenantMembershipRole role) => role >= TenantMembershipRole.Admin;

    /// <summary>Client addresses, user agents, sessions and network attributes are personal data.</summary>
    public static bool SeesRequestContext(TenantMembershipRole role) => role >= TenantMembershipRole.Admin;
}
