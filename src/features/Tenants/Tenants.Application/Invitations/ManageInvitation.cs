// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;
using Pole.Features.Tenants.Events;

namespace Pole.Features.Tenants.Application.Invitations;

public sealed record ManageInvitationRequest(
    string TenantId,
    string InvitationId,
    long ExpectedRevision,
    InvitationActor Actor,
    AuditActor AuditActor
);

public sealed class ManageInvitation(
    IMongoCollection<Tenant> tenants,
    IMongoCollection<TenantInvitation> invitations,
    RotateTenantInvitation rotate,
    AdmitResourceGroups admitResourceGroups,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecord appendAuditRecord,
    MongoRunTransaction transaction
)
{
    public Task<RevokeTenantInvitationOutcome> RevokeAsync(ManageInvitationRequest request, CancellationToken ct) =>
        transaction.InvokeOutcomeAsync<RevokeTenantInvitationOutcome>(
            async (context, cancellationToken) =>
            {
                var tenant = await tenants.Find(context.Session, TenantFilters.ById(request.TenantId))
                    .SingleOrDefaultAsync(cancellationToken);
                if (tenant is null || !InvitationIdentity.CanGrant(tenant, request.Actor, TenantRole.Viewer))
                    return context.Abort(new InvitationForbidden());

                var invitation = await invitations.Find(
                        context.Session,
                        InvitationFilters.ForTenantById(tenant.Id, request.InvitationId))
                    .SingleOrDefaultAsync(cancellationToken);
                if (invitation is null)
                    return context.Abort(new InvitationNotFound());
                if (!InvitationIdentity.CanGrant(tenant, request.Actor, invitation.Role))
                    return context.Abort(new InvitationForbidden());
                if (invitation.Revision != request.ExpectedRevision)
                    return context.Abort(new InvitationRevisionConflict());
                if (invitation.Status != TenantInvitationStatus.Pending)
                    return context.Abort(new InvitationUnavailable());
                await tenants.UpdateOneAsync(
                    context.Session,
                    TenantFilters.ById(tenant.Id),
                    Builders<Tenant>.Update.Inc(item => item.ReferenceFence, 1),
                    cancellationToken: cancellationToken);
                var revoked = invitation with { Status = TenantInvitationStatus.Revoked };
                var replaced = await invitations.ReplaceOneAsync(
                    context.Session,
                    InvitationFilters.ForTenantAtRevision(tenant.Id, invitation.Id, request.ExpectedRevision),
                    revoked,
                    cancellationToken: cancellationToken);
                if (replaced.MatchedCount == 0)
                    return context.Abort(new InvitationRevisionConflict());
                await storeOutboxWrites(context.Session, [Changed(tenant.Id)], cancellationToken);
                await appendAuditRecord(
                    TenantAccessAudit.InvitationRevokedRecord(revoked, request.AuditActor),
                    context.Session,
                    cancellationToken);
                return context.Commit(InvitationDto.From(revoked));
            },
            ct);

    public Task<ResendTenantInvitationOutcome> ResendAsync(ManageInvitationRequest request, CancellationToken ct) =>
        RotateAsync(request, null, ct);

    public Task<ResendTenantInvitationOutcome> RotateAsync(
        ManageInvitationRequest request,
        TenantRoleAssignment? requestedRoles,
        CancellationToken ct) => transaction.InvokeOutcomeAsync<ResendTenantInvitationOutcome>(
        async (context, cancellationToken) =>
        {
            var tenant = await tenants.Find(context.Session, TenantFilters.ById(request.TenantId))
                .SingleOrDefaultAsync(cancellationToken);
            if (tenant is null || !InvitationIdentity.CanGrant(tenant, request.Actor, TenantRole.Viewer))
                return context.Abort(new InvitationForbidden());

            var invitation = await invitations.Find(
                    context.Session,
                    InvitationFilters.ForTenantById(tenant.Id, request.InvitationId))
                .SingleOrDefaultAsync(cancellationToken);
            if (invitation is null)
                return context.Abort(new InvitationNotFound());
            var roles = requestedRoles ?? invitation.Assignment();
            if (!InvitationIdentity.CanGrant(tenant, request.Actor, invitation.Role) ||
                !InvitationIdentity.CanGrant(tenant, request.Actor, roles.Role))
                return context.Abort(new InvitationForbidden());
            if (invitation.Revision != request.ExpectedRevision)
                return context.Abort(new InvitationRevisionConflict());
            if (invitation.Status != TenantInvitationStatus.Pending)
                return context.Abort(new InvitationUnavailable());
            if (await admitResourceGroups(
                    new AdmitResourceGroupsRequest(tenant.Id, roles.GroupIds()),
                    context.Session,
                    cancellationToken) is ResourceGroupsUnavailable unavailableGroups)
                return context.Abort(unavailableGroups);
            var rotated = await rotate.InvokeAsync(
                context.Session,
                invitation,
                roles,
                new InvitationIssuer(request.Actor.Subject, TenantInvitationIssuerKind.Member),
                cancellationToken);
            return rotated switch
            {
                TenantInvitation updated => await CommitAsync(updated),
                InvitationRevisionConflict conflict => context.Abort(conflict),
                InvitationEncryptionUnavailable unavailable => context.Abort(unavailable),
            };

            async Task<MongoTransactionDecision<ResendTenantInvitationOutcome>> CommitAsync(TenantInvitation updated)
            {
                await appendAuditRecord(
                    TenantAccessAudit.InvitationRotatedRecord(invitation, updated, request.AuditActor),
                    context.Session,
                    cancellationToken);
                return context.Commit(InvitationDto.From(updated));
            }
        },
        ct);

    internal static OutboxWrite Changed(string tenantId) =>
        OutboxWrite.Create(new TenantMembersChangedEvent(EventCore.Create(tenantId)));
}
