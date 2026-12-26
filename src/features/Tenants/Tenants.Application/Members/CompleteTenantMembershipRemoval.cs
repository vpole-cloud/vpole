// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;
using Pole.Features.Users.Contracts;

namespace Pole.Features.Tenants.Application.Members;

/// <summary>
///     Finishes the removal of a member that the caller's transaction already took out of its tenant: repairs the
///     user's default tenant and announces the change. The account stays, and the caller records the audit entry.
/// </summary>
internal sealed class CompleteTenantMembershipRemoval(
    IMongoCollection<Tenant> tenants,
    ReconcileUserDefaultTenant reconcileDefault,
    StoreOutboxWrites storeOutboxWrites
)
{
    public async Task InvokeAsync(
        IClientSessionHandle session,
        TenantMember removed,
        CancellationToken ct)
    {
        var remaining = await tenants.Find(session, TenantFilters.ForMemberUser(removed.UserId)).ToListAsync(ct);
        await reconcileDefault(
            new ReconcileUserDefaultTenantRequest(removed.UserId, remaining.Select(item => item.Id).ToArray()),
            session,
            ct);
        var defaultTenantId = remaining.FirstOrDefault(item => item.Members.Any(member =>
                member.UserId == removed.UserId && member.IsDefault))
            ?.Id ?? remaining.FirstOrDefault()?.Id;
        if (defaultTenantId is not null)
            await tenants.UpdateOneAsync(
                session,
                TenantFilters.ByIdForMemberUser(defaultTenantId, removed.UserId),
                TenantUpdates.SetMemberDefault(true),
                cancellationToken: ct);
        await storeOutboxWrites(
            session,
            [
                TenantAccessEventExtensions.MembershipChanged(removed.TenantId, removed.UserId),
                TenantAccessEventExtensions.MembershipEnded(removed.TenantId, removed.UserId),
            ],
            ct);
    }
}
