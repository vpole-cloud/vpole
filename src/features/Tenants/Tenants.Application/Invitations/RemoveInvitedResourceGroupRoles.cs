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
///     Ends the roles that pending invitations offer in a deleted group. An invitation with another role keeps its
///     link and revision, to which the protected delivery token is bound; one without another role is revoked.
/// </summary>
internal sealed class RemoveInvitedResourceGroupRoles(
    IMongoCollection<TenantInvitation> invitations,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public async Task InvokeAsync(
        IClientSessionHandle session,
        RemoveResourceGroupRolesRequest request,
        CancellationToken ct)
    {
        var affected = await invitations
            .Find(session, InvitationFilters.PendingInGroup(request.TenantId, request.ResourceGroupId))
            .ToListAsync(ct);
        foreach (var invitation in affected)
        {
            var remaining = invitation.ResourceGroupRoles.RemoveAll(role =>
                role.ResourceGroupId == request.ResourceGroupId);
            var revoked = invitation.Role is null && remaining.IsEmpty;
            var updated = revoked
                ? invitation with { Status = TenantInvitationStatus.Revoked }
                : invitation with { ResourceGroupRoles = remaining };
            await invitations.ReplaceOneAsync(
                session,
                InvitationFilters.AtRevision(invitation.Id, invitation.Revision),
                updated,
                cancellationToken: ct);
            await appendAuditRecord(
                revoked
                    ? TenantAccessAudit.InvitationRevokedWithGroupRecord(
                        updated,
                        request.ResourceGroupId,
                        request.ResourceGroupName)
                    : TenantAccessAudit.InvitationGroupRoleEndedRecord(
                        invitation,
                        updated,
                        request.ResourceGroupId,
                        request.ResourceGroupName),
                session,
                ct);
        }

        if (affected.Count > 0)
            await storeOutboxWrites(session, [ManageInvitation.Changed(request.TenantId)], ct);
    }
}
