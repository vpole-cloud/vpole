// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Tenants.Application.Auditing;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Invitations;

/// <summary>
///     Ends the roles that pending invitations offer in a deleted group, inside the caller's transaction and with a
///     fixed number of database calls. An invitation with another role keeps its link and revision, to which the
///     protected delivery token is bound; one without another role is revoked.
/// </summary>
internal delegate Task RemoveInvitedResourceGroupRoles(
    RemoveResourceGroupRolesRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoRemoveInvitedResourceGroupRoles(
    IMongoCollection<TenantInvitation> invitations,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecords appendAuditRecords
)
{
    public async Task InvokeAsync(
        RemoveResourceGroupRolesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var affected = await invitations.Find(
                session,
                InvitationFilters.PendingInGroup(request.TenantId, request.ResourceGroupId))
            .ToListAsync(ct);
        if (affected.Count == 0)
            return;

        var changes = affected.Select(invitation => (Before: invitation, After: WithoutGroup(invitation, request)))
            .ToArray();
        var replaced = await invitations.BulkWriteAsync(
            session,
            changes.Select(change => new ReplaceOneModel<TenantInvitation>(
                InvitationFilters.AtRevision(change.Before.Id, change.Before.Revision),
                change.After)),
            new BulkWriteOptions { IsOrdered = true },
            ct);
        // The transaction read these invitations, so a write conflict, not a missing match, is the only race.
        if (replaced.MatchedCount != changes.Length)
            throw new InvalidOperationException("A pending invitation changed during the resource-group deletion.");

        await appendAuditRecords(
            changes.Select(change => change.After.Status == TenantInvitationStatus.Revoked
                    ? TenantAccessAudit.InvitationRevokedWithGroupRecord(
                        change.After,
                        request.ResourceGroupId,
                        request.ResourceGroupName)
                    : TenantAccessAudit.InvitationGroupRoleEndedRecord(
                        change.Before,
                        change.After,
                        request.ResourceGroupId,
                        request.ResourceGroupName))
                .ToArray(),
            session,
            ct);
        await storeOutboxWrites(session, [ManageInvitation.Changed(request.TenantId)], ct);
    }

    private static TenantInvitation WithoutGroup(TenantInvitation invitation, RemoveResourceGroupRolesRequest request)
    {
        var remaining
            = invitation.ResourceGroupRoles.RemoveAll(role => role.ResourceGroupId == request.ResourceGroupId);
        return invitation.Role is null && remaining.IsEmpty
            ? invitation with { Status = TenantInvitationStatus.Revoked }
            : invitation with { ResourceGroupRoles = remaining };
    }
}
