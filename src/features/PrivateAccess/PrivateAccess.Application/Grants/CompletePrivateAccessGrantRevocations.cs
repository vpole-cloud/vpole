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

/// <summary>Active grants of one tenant that the caller's transaction loaded. The user is null when no administrator asked.</summary>
internal sealed record CompletePrivateAccessGrantRevocationsRequest(
    string TenantId,
    IReadOnlyList<PrivateAccessGrant> Grants,
    string? ActorUserId,
    AuditActor Actor
);

/// <summary>
///     Revokes the grants, announces each revocation and records it in the audit log, with a fixed number of
///     database calls however many grants there are.
/// </summary>
internal delegate Task CompletePrivateAccessGrantRevocations(
    CompletePrivateAccessGrantRevocationsRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoCompletePrivateAccessGrantRevocations(
    IMongoCollection<PrivateAccessGrant> grants,
    LoadRegisteredResources loadResources,
    StoreOutboxWrites storeOutboxWrites,
    AppendTenantAuditRecords appendAuditRecords,
    TimeProvider timeProvider
)
{
    public async Task InvokeAsync(
        CompletePrivateAccessGrantRevocationsRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (request.Grants.Count == 0)
            return;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var revoked = request.Grants
            .Select(grant => (Before: grant, After: grant.Revoke(request.ActorUserId, now)))
            .ToArray();
        // Each grant is replaced at the revision the caller loaded; another tenant's grant matches nothing.
        var changed = await grants.BulkWriteAsync(
            session,
            revoked.Select(item => new ReplaceOneModel<PrivateAccessGrant>(
                PrivateAccessFilters.GrantRevision(request.TenantId, item.Before.Id, item.Before.Revision),
                item.After)),
            new BulkWriteOptions { IsOrdered = true },
            ct);
        if (changed.ModifiedCount != revoked.Length)
            throw new InvalidOperationException("A grant changed during its revocation transaction.");

        await storeOutboxWrites(
            session,
            revoked.Select(item => OutboxWrite.Create(
                    new PrivateAccessGrantRevokedEvent(item.After.Id, item.After.Revision)
                    {
                        EventCore = EventCore.Create(request.TenantId),
                    }))
                .ToArray(),
            ct);
        var resources = await loadResources(
            new LoadRegisteredResourcesRequest(
                request.TenantId,
                revoked.Select(item => new RegisteredResourceIdentity(
                        ResourceTypeId.Create(item.After.ResourceType),
                        item.After.ResourceId))
                    .Distinct()
                    .ToArray()),
            ct);
        var byIdentity = resources.ToDictionary(resource => (resource.ResourceTypeId.Value, resource.ResourceId));
        await appendAuditRecords(
            revoked.Select(item => PrivateAccessGrantAudit.RevokedRecord(
                    item.After,
                    byIdentity.GetValueOrDefault((item.After.ResourceType, item.After.ResourceId)),
                    request.Actor))
                .ToArray(),
            session,
            ct);
    }
}
