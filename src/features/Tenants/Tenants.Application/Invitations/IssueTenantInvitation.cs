// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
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

public union IssuedTenantInvitation(
    TenantInvitation,
    InvitationAlreadyPending,
    InvitationEncryptionUnavailable);

/// <summary>The live pending invitation that a reissue superseded, and its next revision.</summary>
public sealed record ReplacedTenantInvitation(
    TenantInvitation Previous,
    TenantInvitation Current
);

public union ReissuedTenantInvitation(
    TenantInvitation,
    ReplacedTenantInvitation,
    InvitationRevisionConflict,
    InvitationEncryptionUnavailable);

/// <summary>
///     Writes a new pending invitation into the recipient's tenant slot, with its delivery request, inside the
///     caller's transaction. The caller has already authorized the issuer and records the audit entry. A slot
///     whose invitation expired, was revoked or was accepted is free and receives a new invitation.
/// </summary>
internal sealed class IssueTenantInvitation(
    IMongoCollection<Tenant> tenants,
    IMongoCollection<TenantInvitation> invitations,
    IEnvelopeEncryptionService encryption,
    RotateTenantInvitation rotate,
    StoreOutboxWrites storeOutboxWrites,
    TimeProvider timeProvider
)
{
    /// <summary>Issues an invitation unless one is still pending for the recipient.</summary>
    public async Task<IssuedTenantInvitation> InvokeAsync(
        IClientSessionHandle session,
        Tenant tenant,
        string normalizedEmail,
        TenantRoleAssignment roles,
        InvitationIssuer issuer,
        CancellationToken ct)
    {
        var existing = await FindSlotAsync(session, tenant, normalizedEmail, ct);
        if (IsLive(existing))
            return new InvitationAlreadyPending();
        return await CreateAsync(session, tenant, normalizedEmail, roles, issuer, existing, ct) switch
        {
            TenantInvitation invitation => invitation,
            InvitationEncryptionUnavailable unavailable => unavailable,
        };
    }

    /// <summary>
    ///     Issues an invitation, rotating one that is still pending for the recipient: its earlier links stop
    ///     working and it takes the given roles, issuer and a full lifetime.
    /// </summary>
    public async Task<ReissuedTenantInvitation> ReissueAsync(
        IClientSessionHandle session,
        Tenant tenant,
        string normalizedEmail,
        TenantRoleAssignment roles,
        InvitationIssuer issuer,
        CancellationToken ct)
    {
        var existing = await FindSlotAsync(session, tenant, normalizedEmail, ct);
        if (IsLive(existing))
        {
            return await rotate.InvokeAsync(session, existing, roles, issuer, ct) switch
            {
                TenantInvitation current => new ReplacedTenantInvitation(existing, current),
                InvitationRevisionConflict conflict => conflict,
                InvitationEncryptionUnavailable unavailable => unavailable,
            };
        }

        return await CreateAsync(session, tenant, normalizedEmail, roles, issuer, existing, ct) switch
        {
            TenantInvitation invitation => invitation,
            InvitationEncryptionUnavailable unavailable => unavailable,
        };
    }

    private async Task<TenantInvitation?> FindSlotAsync(
        IClientSessionHandle session,
        Tenant tenant,
        string normalizedEmail,
        CancellationToken ct) => await invitations.Find(
            session,
            InvitationFilters.ById(InvitationIdentity.Slot(tenant.Id, normalizedEmail)))
        .SingleOrDefaultAsync(ct);

    private bool IsLive([NotNullWhen(true)] TenantInvitation? invitation) =>
        invitation is { Status: TenantInvitationStatus.Pending } &&
        invitation.ExpiresAtUtc > timeProvider.GetUtcNow().UtcDateTime;

    private async Task<CreatedTenantInvitation> CreateAsync(
        IClientSessionHandle session,
        Tenant tenant,
        string normalizedEmail,
        TenantRoleAssignment roles,
        InvitationIssuer issuer,
        TenantInvitation? existing,
        CancellationToken ct)
    {
        var id = InvitationIdentity.Slot(tenant.Id, normalizedEmail);
        var now = timeProvider.GetUtcNow().UtcDateTime;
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
            roles,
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

internal union CreatedTenantInvitation(TenantInvitation, InvitationEncryptionUnavailable);
