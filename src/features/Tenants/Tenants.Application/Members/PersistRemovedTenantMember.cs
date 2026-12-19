// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Members;

public sealed record RemoveTenantMember(
    string TenantId,
    string MemberId,
    TenantMemberActor Actor,
    AuditActor AuditActor
);

public sealed record TenantMemberRemoved(
    string MemberId
);

public union PersistRemovedTenantMemberOutcome(
    TenantMemberRemoved,
    TenantNotFound,
    TenantMemberNotFound,
    TenantLastOwner,
    TenantMemberManagementForbidden);

public delegate Task<PersistRemovedTenantMemberOutcome> PersistRemovedTenantMember(
    RemoveTenantMember request,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistRemovedTenantMember(
    IMongoCollection<Tenant> _tenants,
    CompleteTenantMembershipRemoval completeRemoval,
    AppendTenantAuditRecord appendAuditRecord,
    RunMongoOutcomeTransaction<PersistRemovedTenantMemberOutcome> runTransaction
)
{
    public Task<PersistRemovedTenantMemberOutcome> InvokeAsync(
        RemoveTenantMember request,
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

            if (!request.Actor.CanManage(tenant, existingMember, null))
                return transaction.Abort(new TenantMemberManagementForbidden());

            if (existingMember.Role == TenantRole.Owner &&
                tenant.Members.Count(member => member.Role == TenantRole.Owner) == 1)
                return transaction.Abort(new TenantLastOwner(request.TenantId, request.MemberId));

            var result = await _tenants.UpdateOneAsync(
                transaction.Session,
                TenantFilters.ByIdWithMemberAndOwnerCanBeRemoved(request.TenantId, request.MemberId),
                TenantUpdates.RemoveMember(request.MemberId),
                cancellationToken: ct);
            if (result.ModifiedCount != 0)
            {
                await completeRemoval.InvokeAsync(transaction.Session, existingMember, ct);
                await appendAuditRecord(
                    TenantAccessAudit.RemovedRecord(existingMember, request.AuditActor),
                    transaction.Session,
                    ct);
                return transaction.Commit(new TenantMemberRemoved(request.MemberId));
            }

            var failure = await TenantMemberMutationFailures.ResolveAsync(
                _tenants,
                transaction.Session,
                request.TenantId,
                request.MemberId,
                ct);
            PersistRemovedTenantMemberOutcome outcome = failure switch
            {
                TenantNotFound error => error,
                TenantMemberNotFound error => error,
                TenantLastOwner error => error,
            };
            return transaction.Abort(outcome);
        },
        cancellationToken);
}
