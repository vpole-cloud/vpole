// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Encryption;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;
using Pole.Features.Tenants.Events;

namespace Pole.Features.Tenants.Application.Invitations;

public union RotatedTenantInvitation(
    TenantInvitation,
    InvitationRevisionConflict,
    InvitationEncryptionUnavailable);

/// <summary>
///     Writes the next revision of a pending invitation inside the caller's transaction: a new secret, so earlier
///     links stop working, the given role and issuer, a full lifetime and a new delivery request. The caller has
///     already checked that the invitation is pending and that the issuer may grant the role, and records the
///     audit entry.
/// </summary>
public sealed class RotateTenantInvitation(
    IMongoCollection<Tenant> tenants,
    IMongoCollection<TenantInvitation> invitations,
    IEnvelopeEncryptionService encryption,
    StoreOutboxWrites storeOutboxWrites,
    TimeProvider timeProvider
)
{
    public async Task<RotatedTenantInvitation> InvokeAsync(
        IClientSessionHandle session,
        TenantInvitation invitation,
        TenantRoleAssignment roles,
        InvitationIssuer issuer,
        CancellationToken ct)
    {
        var token = InvitationIdentity.CreateToken();
        var revision = invitation.Revision + 1;
        var protectedToken = await encryption.EncryptStringAsync(
            token,
            EnvelopeEncryptionContext.ForTenant(
                invitation.TenantId,
                "TenantInvitation",
                invitation.Id,
                "delivery-token",
                revision),
            ct);
        if (protectedToken is not EncryptedValue encrypted)
            return new InvitationEncryptionUnavailable();
        var updated = invitation with
        {
            Role = roles.Role, ResourceGroupRoles = roles.ResourceGroupRoles,
            IssuerId = issuer.Subject, IssuerKind = issuer.Kind,
            TokenHash = InvitationIdentity.Hash(token),
            DeliveryToken = encrypted, Revision = revision,
            ExpiresAtUtc = timeProvider.GetUtcNow().UtcDateTime + TenantInvitation.Lifetime,
            DeliveryStatus = InvitationDeliveryStatus.Pending,
        };
        // Any concurrent issuer downgrade/removal conflicts with this same tenant write.
        await tenants.UpdateOneAsync(
            session,
            TenantFilters.ById(invitation.TenantId),
            Builders<Tenant>.Update.Inc(item => item.ReferenceFence, 1),
            cancellationToken: ct);
        var replaced = await invitations.ReplaceOneAsync(
            session,
            InvitationFilters.ForTenantAtRevision(invitation.TenantId, invitation.Id, invitation.Revision),
            updated,
            cancellationToken: ct);
        if (replaced.MatchedCount == 0)
            return new InvitationRevisionConflict();
        await storeOutboxWrites(
            session,
            [
                OutboxWrite.Create(
                    new TenantInvitationDeliveryRequested(updated.Id, revision, EventCore.Create(updated.TenantId))),
                ManageInvitation.Changed(updated.TenantId)
            ],
            ct);
        return updated;
    }
}
