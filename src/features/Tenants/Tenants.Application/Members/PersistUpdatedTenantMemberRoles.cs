// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Members;

public sealed record UpdateTenantMemberRoles(
    string TenantId,
    string MemberId,
    TenantRoleAssignment Roles,
    long ExpectedRevision,
    TenantMemberActor Actor,
    AuditActor AuditActor
);

public union PersistUpdatedTenantMemberRolesOutcome(
    TenantMember,
    TenantNotFound,
    TenantMemberNotFound,
    TenantLastOwner,
    TenantMemberManagementForbidden,
    TenantMemberRevisionConflict,
    ResourceGroupsUnavailable);

public delegate Task<PersistUpdatedTenantMemberRolesOutcome> PersistUpdatedTenantMemberRoles(
    UpdateTenantMemberRoles request,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistUpdatedTenantMemberRoles(
    IMongoCollection<Tenant> _tenants,
    AdmitResourceGroups admitResourceGroups,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecord appendAuditRecord,
    RunMongoOutcomeTransaction<PersistUpdatedTenantMemberRolesOutcome> runTransaction
)
{
    public Task<PersistUpdatedTenantMemberRolesOutcome> InvokeAsync(
        UpdateTenantMemberRoles request,
        CancellationToken cancellationToken = default) => runTransaction(
        async (transaction, ct) =>
        {
            var tenant = await _tenants.Find(transaction.Session, TenantFilters.ById(request.TenantId))
                .FirstOrDefaultAsync(ct);
            if (tenant is null)
                return transaction.Abort(new TenantNotFound(request.TenantId));

            var existingMember = tenant.Members.FirstOrDefault(member => member.Id == request.MemberId);
            if (existingMember is null)
                return transaction.Abort(new TenantMemberNotFound(request.TenantId, request.MemberId));

            if (!request.Actor.CanManage(tenant, existingMember, request.Roles.Role))
                return transaction.Abort(new TenantMemberManagementForbidden());

            if (existingMember.Revision != request.ExpectedRevision)
                return transaction.Abort(new TenantMemberRevisionConflict(request.TenantId, request.MemberId));

            if (existingMember.Assignment().IsSameAs(request.Roles))
                return transaction.Abort(existingMember);

            var removesOwner = request.Roles.Role != TenantRole.Owner;
            if (existingMember.Role == TenantRole.Owner && removesOwner &&
                tenant.Members.Count(member => member.Role == TenantRole.Owner) == 1)
                return transaction.Abort(new TenantLastOwner(request.TenantId, request.MemberId));

            // A role kept in a group that is being deleted ends with the group, so only new grants are admitted.
            var granted = request.Roles.ResourceGroupRoles.Except(existingMember.ResourceGroupRoles)
                .Select(role => role.ResourceGroupId)
                .ToArray();
            if (await admitResourceGroups(
                    new AdmitResourceGroupsRequest(tenant.Id, granted),
                    transaction.Session,
                    ct) is ResourceGroupsUnavailable unavailable)
                return transaction.Abort(unavailable);

            var updatedTenant = await _tenants.FindOneAndUpdateAsync(
                transaction.Session,
                removesOwner
                    ? TenantFilters.ByIdWithMemberAndOwnerCanBeRemoved(request.TenantId, request.MemberId)
                    : TenantFilters.ByIdWithMember(request.TenantId, request.MemberId),
                TenantUpdates.SetMemberRoles(request.Roles),
                new FindOneAndUpdateOptions<Tenant> { ReturnDocument = ReturnDocument.After },
                ct);
            var updatedMember = updatedTenant?.Members.FirstOrDefault(member => member.Id == request.MemberId);
            if (updatedMember is not null)
            {
                await storeOutboxWrites(
                    transaction.Session,
                    [TenantAccessEventExtensions.MembershipChanged(request.TenantId, updatedMember.UserId)],
                    ct);
                await appendAuditRecord(
                    TenantAccessAudit.RoleChangedRecord(existingMember, updatedMember, request.AuditActor),
                    transaction.Session,
                    ct);
                return transaction.Commit(updatedMember);
            }

            var failure = await TenantMemberMutationFailures.ResolveAsync(
                _tenants,
                transaction.Session,
                request.TenantId,
                request.MemberId,
                ct);
            PersistUpdatedTenantMemberRolesOutcome outcome = failure switch
            {
                TenantNotFound error => error,
                TenantMemberNotFound error => error,
                TenantLastOwner error => error,
            };
            return transaction.Abort(outcome);
        },
        cancellationToken);
}
