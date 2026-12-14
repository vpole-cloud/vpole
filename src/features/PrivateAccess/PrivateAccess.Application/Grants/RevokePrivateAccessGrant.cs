// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.PrivateAccess.Application.Mongo;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.PrivateAccess.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Contracts;
using Pole.Workloads;

namespace Pole.Features.PrivateAccess.Application.Grants;

public sealed record PrivateAccessGrantRevoked;

public union PersistRevokePrivateAccessGrantOutcome(
    PrivateAccessGrantRevoked,
    PrivateAccessManageRoleRequired,
    PrivateAccessGrantMissing);

public sealed record PrivateAccessGrantMissing;

public delegate Task<PersistRevokePrivateAccessGrantOutcome> RevokePrivateAccessGrant(
    string tenantId,
    string grantId,
    string actorUserId,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoRevokePrivateAccessGrant(
    RunMongoOutcomeTransaction<PersistRevokePrivateAccessGrantOutcome> transactions,
    LoadTenantMember loadTenantMember,
    IMongoCollection<PrivateAccessGrant> grants,
    LoadRegisteredResource loadResource,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
)
{
    public Task<PersistRevokePrivateAccessGrantOutcome> InvokeAsync(
        string tenantId,
        string grantId,
        string actorUserId,
        AuditActor actor,
        CancellationToken cancellationToken = default) => transactions(
        async (transaction, ct) =>
        {
            var member = await loadTenantMember(
                new LoadTenantMemberRequest(TenantId: tenantId, UserId: actorUserId),
                session: transaction.Session,
                cancellationToken: ct);
            if (member is not TenantMemberSnapshot snapshot ||
                !PrivateAccessPermissions.Grants(snapshot, PrivateAccessPermissions.GrantsManage))
                return transaction.Abort(
                    new PersistRevokePrivateAccessGrantOutcome(new PrivateAccessManageRoleRequired()));

            var grant = await grants.Find(transaction.Session, PrivateAccessFilters.Grant(tenantId, grantId))
                .FirstOrDefaultAsync(ct);
            if (grant is null)
                return transaction.Abort(new PersistRevokePrivateAccessGrantOutcome(new PrivateAccessGrantMissing()));
            if (grant.State is RevokedPrivateAccessGrant)
                return transaction.Abort(new PersistRevokePrivateAccessGrantOutcome(new PrivateAccessGrantRevoked()));

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var updated = grant.Revoke(actorUserId, now);
            var changed = await grants.ReplaceOneAsync(
                transaction.Session,
                PrivateAccessFilters.GrantRevision(tenantId, grantId, grant.Revision),
                updated,
                cancellationToken: ct);
            if (changed.ModifiedCount != 1)
                throw new InvalidOperationException("Grant changed during revocation transaction.");
            await storeOutboxWrites(
                transaction.Session,
                [
                    OutboxWrite.Create(
                        new PrivateAccessGrantRevokedEvent(grantId, updated.Revision)
                        {
                            EventCore = EventCore.Create(tenantId),
                        }),
                ],
                ct);
            var resource = await loadResource(
                new LoadRegisteredResourceRequest(
                    tenantId,
                    ResourceTypeId.Create(grant.ResourceType),
                    grant.ResourceId),
                ct);
            await appendAuditRecord(
                PrivateAccessGrantAudit.RevokedRecord(updated, resource, actor),
                transaction.Session,
                ct);
            return transaction.Commit(new PersistRevokePrivateAccessGrantOutcome(new PrivateAccessGrantRevoked()));
        },
        cancellationToken);
}
