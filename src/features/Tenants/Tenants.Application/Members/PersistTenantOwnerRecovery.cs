// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Endpoints;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Members;

/// <summary>A platform administrator's Owner recovery for one email address, with its mandatory reason.</summary>
public sealed record RecoverTenantOwner(
    string TenantId,
    string Email,
    string Reason,
    string AdministratorId,
    string? AdministratorEmail,
    AuditActor AuditActor
);

public delegate Task<RecoverTenantOwnerOutcome> PersistTenantOwnerRecovery(
    RecoverTenantOwner request,
    CancellationToken cancellationToken = default);

/// <summary>
///     Promotes the current member with the email to Owner, or issues an Owner invitation that grants
///     membership only when accepted, replacing one still pending for the email. It never demotes or removes
///     anyone. The change, its outbox writes and
///     both audit records commit in one transaction.
/// </summary>
internal sealed class MongoPersistTenantOwnerRecovery(
    IMongoCollection<Tenant> tenants,
    IssueTenantInvitation issueInvitation,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendPlatformAuditRecord,
    AppendTenantAuditRecord appendTenantAuditRecord,
    MongoRunTransaction transaction
)
{
    public Task<RecoverTenantOwnerOutcome> InvokeAsync(
        RecoverTenantOwner request,
        CancellationToken cancellationToken = default) => transaction.InvokeOutcomeAsync<RecoverTenantOwnerOutcome>(
        async (context, ct) =>
        {
            var tenant = await tenants.Find(context.Session, TenantFilters.ById(request.TenantId))
                .SingleOrDefaultAsync(ct);
            if (tenant is null)
                return context.Abort(new TenantNotFound(request.TenantId));

            var email = InvitationIdentity.NormalizeEmail(request.Email);
            // Recovery is for someone else: an administrator who needs access is invited by an Owner.
            if (TargetsAdministrator(request, tenant, email))
                return context.Abort(new OwnerRecoverySelfTarget(tenant.Id));

            var member = tenant.Members.FirstOrDefault(item => InvitationIdentity.NormalizeEmail(item.Email) == email);
            if (member is { Role: TenantRole.Owner })
            {
                // Nothing changes, but the request and its reason stay traceable in the platform log.
                await appendPlatformAuditRecord(
                    TenantAudit.PlatformOwnerConfirmedRecord(
                        tenant,
                        TenantAccessAudit.Subject(member),
                        request.Reason,
                        request.AuditActor),
                    context.Session,
                    ct);
                return context.Commit(TenantOwnerRecoveryDto.AlreadyOwner(tenant.Id, email, member));
            }

            if (member is not null)
            {
                var updatedTenant = await tenants.FindOneAndUpdateAsync(
                    context.Session,
                    TenantFilters.ByIdWithMember(tenant.Id, member.Id),
                    TenantUpdates.SetMemberRoles(member.Assignment() with { Role = TenantRole.Owner }),
                    new FindOneAndUpdateOptions<Tenant> { ReturnDocument = ReturnDocument.After },
                    ct);
                // The transaction read this member, so a write conflict, not a missing match, is the only race.
                var promoted = updatedTenant?.Members.FirstOrDefault(item => item.Id == member.Id) ??
                    throw new InvalidOperationException(
                        "The member loaded in this transaction is missing from its tenant.");

                await storeOutboxWrites(
                    context.Session,
                    [TenantAccessEventExtensions.MembershipChanged(tenant.Id, promoted.UserId)],
                    ct);
                await AppendAuditAsync(
                    request,
                    tenant,
                    new TenantAudit.OwnerRecovery(
                        TenantAccessAudit.Subject(promoted),
                        member.Assignment(),
                        promoted.Assignment(),
                        false),
                    context.Session,
                    ct);
                return context.Commit(TenantOwnerRecoveryDto.Promoted(tenant.Id, email, promoted));
            }

            // A pending invitation for the email is replaced: its link stops working.
            var issued = await issueInvitation.ReissueAsync(
                context.Session,
                tenant,
                email,
                TenantRoleAssignment.TenantWide(TenantRole.Owner),
                new InvitationIssuer(request.AdministratorId, TenantInvitationIssuerKind.PlatformRecovery),
                ct);
            return issued switch
            {
                TenantInvitation invitation => await CommitInvitationAsync(invitation, null),
                ReplacedTenantInvitation replaced => await CommitInvitationAsync(replaced.Current, replaced.Previous),
                InvitationRevisionConflict conflict => context.Abort(conflict),
                InvitationEncryptionUnavailable unavailable => context.Abort(unavailable),
            };

            async Task<MongoTransactionDecision<RecoverTenantOwnerOutcome>> CommitInvitationAsync(
                TenantInvitation invitation,
                TenantInvitation? previous)
            {
                await AppendAuditAsync(
                    request,
                    tenant,
                    new TenantAudit.OwnerRecovery(
                        TenantAccessAudit.Subject(invitation),
                        previous?.Assignment(),
                        invitation.Assignment(),
                        previous is not null),
                    context.Session,
                    ct);
                return context.Commit(TenantOwnerRecoveryDto.Invited(invitation, previous is not null));
            }
        },
        cancellationToken);

    private static bool TargetsAdministrator(RecoverTenantOwner request, Tenant tenant, string email) =>
        (request.AdministratorEmail is { } own && InvitationIdentity.NormalizeEmail(own) == email) ||
        tenant.Members.Any(member =>
            member.UserId == request.AdministratorId && InvitationIdentity.NormalizeEmail(member.Email) == email);

    private async Task AppendAuditAsync(
        RecoverTenantOwner request,
        Tenant tenant,
        TenantAudit.OwnerRecovery recovery,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        await appendPlatformAuditRecord(
            TenantAudit.PlatformOwnerRecoveredRecord(
                tenant,
                recovery,
                request.Reason,
                request.AuditActor),
            session,
            ct);
        await appendTenantAuditRecord(
            TenantAudit.TenantOwnerRecoveredRecord(
                tenant,
                recovery,
                request.Reason,
                request.AuditActor),
            session,
            ct);
    }
}
