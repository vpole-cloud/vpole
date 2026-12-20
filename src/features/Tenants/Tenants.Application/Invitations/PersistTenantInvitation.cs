// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Invitations;

public sealed record CreateTenantInvitation(
    string TenantId,
    string Email,
    TenantRoleAssignment Roles,
    InvitationActor Actor,
    AuditActor AuditActor
);

public delegate Task<CreateTenantInvitationOutcome> PersistTenantInvitation(
    CreateTenantInvitation request,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistTenantInvitation(
    IMongoCollection<Tenant> tenants,
    IssueTenantInvitation issue,
    AdmitResourceGroups admitResourceGroups,
    AppendTenantAuditRecord appendAuditRecord,
    MongoRunTransaction transaction
)
{
    public Task<CreateTenantInvitationOutcome> InvokeAsync(
        CreateTenantInvitation request,
        CancellationToken cancellationToken = default) => transaction.InvokeOutcomeAsync<CreateTenantInvitationOutcome>(
        async (context, ct) =>
        {
            var tenant = await tenants.Find(context.Session, TenantFilters.ById(request.TenantId))
                .SingleOrDefaultAsync(ct);
            if (tenant is null)
                return context.Abort(new TenantNotFound(request.TenantId));
            if (!InvitationIdentity.CanGrant(tenant, request.Actor, request.Roles.Role))
                return context.Abort(new InvitationForbidden());

            var email = InvitationIdentity.NormalizeEmail(request.Email);
            if (tenant.Members.Any(member => InvitationIdentity.NormalizeEmail(member.Email) == email))
                return context.Abort(new InvitationRecipientAlreadyMember());

            if (await admitResourceGroups(
                    new AdmitResourceGroupsRequest(tenant.Id, request.Roles.GroupIds()),
                    context.Session,
                    ct) is ResourceGroupsUnavailable unavailableGroups)
                return context.Abort(unavailableGroups);

            var issued = await issue.InvokeAsync(
                context.Session,
                tenant,
                email,
                request.Roles,
                new InvitationIssuer(request.Actor.Subject, TenantInvitationIssuerKind.Member),
                ct);
            return issued switch
            {
                TenantInvitation invitation => await CommitAsync(invitation),
                InvitationAlreadyPending pending => context.Abort(pending),
                InvitationEncryptionUnavailable unavailable => context.Abort(unavailable),
            };

            async Task<MongoTransactionDecision<CreateTenantInvitationOutcome>> CommitAsync(TenantInvitation invitation)
            {
                await appendAuditRecord(
                    TenantAccessAudit.InvitationCreatedRecord(invitation, request.AuditActor),
                    context.Session,
                    ct);
                return context.Commit(InvitationDto.From(invitation));
            }
        },
        cancellationToken);
}
