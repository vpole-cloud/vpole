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

/// <summary>Who issues an invitation and where its authority comes from.</summary>
public sealed record InvitationIssuer(
    string Subject,
    TenantInvitationIssuerKind Kind
);

public union IssuedTenantInvitation(TenantInvitation, InvitationAlreadyPending, InvitationEncryptionUnavailable);

/// <summary>
///     Writes a new pending invitation into the recipient's tenant slot, with its delivery request, inside the
///     caller's transaction. The caller has already authorized the issuer and records the audit entry.
/// </summary>
internal sealed class IssueTenantInvitation(
    IMongoCollection<Tenant> tenants,
    IMongoCollection<TenantInvitation> invitations,
    IEnvelopeEncryptionService encryption,
    StoreOutboxWrites storeOutboxWrites,
    TimeProvider timeProvider
)
{
    public async Task<IssuedTenantInvitation> InvokeAsync(
        IClientSessionHandle session,
        Tenant tenant,
        string normalizedEmail,
        TenantRole role,
        InvitationIssuer issuer,
        CancellationToken ct)
    {
        var id = InvitationIdentity.Slot(tenant.Id, normalizedEmail);
        var existing = await invitations.Find(session, InvitationFilters.ById(id)).SingleOrDefaultAsync(ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (existing is { Status: TenantInvitationStatus.Pending } && existing.ExpiresAtUtc > now)
            return new InvitationAlreadyPending();

        var revision = (existing?.Revision ?? 0) + 1;
        var token = InvitationIdentity.CreateToken();
        var protectedToken = await encryption.EncryptStringAsync(
            token,
            EnvelopeEncryptionContext.ForTenant(tenant.Id, "TenantInvitation", id, "delivery-token", revision),
            ct);
        if (protectedToken is not EncryptedValue encrypted)
            return new InvitationEncryptionUnavailable();
        var invitation = TenantInvitation.CreatePending(
            id,
            tenant.Id,
            normalizedEmail,
            role,
            issuer.Subject,
            issuer.Kind,
            InvitationIdentity.Hash(token),
            encrypted,
            revision,
            now);

        // Any concurrent issuer downgrade/removal conflicts with this same tenant write.
        await tenants.UpdateOneAsync(
            session,
            TenantFilters.ById(tenant.Id),
            Builders<Tenant>.Update.Inc(item => item.ReferenceFence, 1),
            cancellationToken: ct);
        await invitations.ReplaceOneAsync(
            session,
            InvitationFilters.ById(id),
            invitation,
            new ReplaceOptions { IsUpsert = true },
            ct);
        await storeOutboxWrites(
            session,
            [
                OutboxWrite.Create(new TenantInvitationDeliveryRequested(id, revision, EventCore.Create(tenant.Id))),
                ManageInvitation.Changed(tenant.Id)
            ],
            ct);
        return invitation;
    }
}
