// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.PrivateAccess.Application.Mongo;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.PrivateAccess.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.PrivateAccess.Application.Grants;

/// <summary>
///     Revokes an active grant that the caller's transaction loaded, announces it and records the audit entry. The
///     user is null when no administrator asked for it.
/// </summary>
internal sealed class CompletePrivateAccessGrantRevocation(
    IMongoCollection<PrivateAccessGrant> grants,
    LoadRegisteredResource loadResource,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
)
{
    public async Task InvokeAsync(
        IClientSessionHandle session,
        PrivateAccessGrant grant,
        string? actorUserId,
        AuditActor actor,
        CancellationToken ct)
    {
        var updated = grant.Revoke(actorUserId, timeProvider.GetUtcNow().UtcDateTime);
        var changed = await grants.ReplaceOneAsync(
            session,
            PrivateAccessFilters.GrantRevision(grant.TenantId, grant.Id, grant.Revision),
            updated,
            cancellationToken: ct);
        if (changed.ModifiedCount != 1)
            throw new InvalidOperationException("Grant changed during revocation transaction.");
        await storeOutboxWrites(
            session,
            [
                OutboxWrite.Create(
                    new PrivateAccessGrantRevokedEvent(grant.Id, updated.Revision)
                    {
                        EventCore = EventCore.Create(grant.TenantId),
                    }),
            ],
            ct);
        var resource = await loadResource(
            new LoadRegisteredResourceRequest(
                grant.TenantId,
                ResourceTypeId.Create(grant.ResourceType),
                grant.ResourceId),
            ct);
        await appendAuditRecord(PrivateAccessGrantAudit.RevokedRecord(updated, resource, actor), session, ct);
    }
}
