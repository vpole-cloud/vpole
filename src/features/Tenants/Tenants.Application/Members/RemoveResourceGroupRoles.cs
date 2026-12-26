// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;
using Pole.ResultType;

namespace Pole.Features.Tenants.Application.Members;

public sealed record RemoveResourceGroupRolesRequest(
    string TenantId,
    string ResourceGroupId,
    string ResourceGroupName
);

/// <summary>
///     Ends every role assigned in a deleted resource group. A member who held no other role leaves the tenant like a
///     removed member. The changes and their audit records commit together, and a repeated request changes nothing.
/// </summary>
public delegate Task RemoveResourceGroupRoles(
    RemoveResourceGroupRolesRequest request,
    CancellationToken cancellationToken = default);

internal sealed class MongoRemoveResourceGroupRoles(
    IMongoCollection<Tenant> tenants,
    CompleteTenantMembershipRemoval completeRemoval,
    RemoveInvitedResourceGroupRoles removeInvitedRoles,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecord appendAuditRecord,
    RunMongoOutcomeTransaction<Unit> runTransaction
)
{
    public Task InvokeAsync(RemoveResourceGroupRolesRequest request, CancellationToken cancellationToken = default) =>
        runTransaction(
            async (transaction, ct) =>
            {
                var session = transaction.Session;
                var tenant = await tenants.Find(session, TenantFilters.ById(request.TenantId)).FirstOrDefaultAsync(ct);
                foreach (var member in tenant?.Members ?? [])
                {
                    var remaining = member.ResourceGroupRoles.RemoveAll(role =>
                        role.ResourceGroupId == request.ResourceGroupId);
                    if (remaining.Count == member.ResourceGroupRoles.Count)
                        continue;

                    if (member.Role is null && remaining.IsEmpty)
                        await RemoveMemberAsync(member, request, session, ct);
                    else
                        await RemoveRoleAsync(
                            member,
                            member with { ResourceGroupRoles = remaining },
                            request,
                            session,
                            ct);
                }

                await removeInvitedRoles(request, session, ct);
                return transaction.Commit(Unit.Value);
            },
            cancellationToken);

    private async Task RemoveMemberAsync(
        TenantMember member,
        RemoveResourceGroupRolesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        await tenants.UpdateOneAsync(
            session,
            TenantFilters.ById(request.TenantId),
            TenantUpdates.RemoveMember(member.Id),
            cancellationToken: ct);
        await completeRemoval.InvokeAsync(session, member, ct);
        await appendAuditRecord(
            TenantAccessAudit.RemovedWithGroupRecord(member, request.ResourceGroupId, request.ResourceGroupName),
            session,
            ct);
    }

    private async Task RemoveRoleAsync(
        TenantMember before,
        TenantMember after,
        RemoveResourceGroupRolesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        await tenants.UpdateOneAsync(
            session,
            TenantFilters.ByIdWithMember(request.TenantId, before.Id),
            TenantUpdates.SetMemberRoles(after.Assignment()),
            cancellationToken: ct);
        await storeOutboxWrites(
            session,
            [TenantAccessEventExtensions.MembershipChanged(request.TenantId, before.UserId)],
            ct);
        await appendAuditRecord(
            TenantAccessAudit.GroupRoleEndedRecord(before, after, request.ResourceGroupId, request.ResourceGroupName),
            session,
            ct);
    }
}
