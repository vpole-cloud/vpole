// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Domain;
using Pole.ResultType;

namespace Pole.Features.Tenants.Application.Tenants;

/// <summary>Creates a tenant and records its creation in the platform log and in the tenant's own log.</summary>
public delegate Task PersistCreatedTenant(
    Tenant tenant,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistCreatedTenant(
    IMongoCollection<Tenant> _tenants,
    StoreOutboxWrites storeOutboxWrites,
    RunMongoOutcomeTransaction<Unit> runTransaction,
    AppendPlatformAuditRecord appendPlatformAuditRecord,
    AppendTenantAuditRecord appendTenantAuditRecord
)
{
    public Task InvokeAsync(Tenant tenant, AuditActor actor, CancellationToken cancellationToken = default) =>
        runTransaction(
            async (transaction, ct) =>
            {
                await _tenants.InsertOneAsync(transaction.Session, tenant, cancellationToken: ct);
                await storeOutboxWrites(
                    transaction.Session,
                    tenant.Members
                        .Select(member => member.UserId)
                        .Distinct(StringComparer.Ordinal)
                        .Select(userId => TenantAccessEventExtensions.MembershipChanged(tenant.Id, userId))
                        .ToArray(),
                    ct);
                await appendPlatformAuditRecord(
                    TenantAudit.PlatformCreatedRecord(tenant, actor),
                    transaction.Session,
                    ct);
                await appendTenantAuditRecord(TenantAudit.TenantCreatedRecord(tenant, actor), transaction.Session, ct);
                return transaction.Commit(Unit.Value);
            },
            cancellationToken);
}
