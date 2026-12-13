// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Quotas.Application.Auditing;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.Quotas.Application.Mongo;
using Pole.Features.Quotas.Domain;

namespace Pole.Features.Quotas.Application.Policies;

/// <summary>New limits for a named tenant, set by the recorded actor.</summary>
public sealed record PersistTenantQuotaPolicyRequest(
    TenantIdentity Tenant,
    QuotaDelta Limits,
    DateTime UpdatedAtUtc,
    AuditActor Actor
);

/// <summary>
///     Stores a tenant's limits and records the changed ones in one transaction. Identical limits leave the
///     stored policy and both audit logs untouched.
/// </summary>
public delegate Task<TenantQuotaPolicy> PersistTenantQuotaPolicy(
    PersistTenantQuotaPolicyRequest request,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistTenantQuotaPolicy(
    IMongoCollection<TenantQuotaPolicy> policies,
    MongoRunTransaction runTransaction,
    AppendPlatformAuditRecord appendPlatformAuditRecord,
    AppendTenantAuditRecord appendTenantAuditRecord,
    QuotaCatalog catalog
)
{
    public Task<TenantQuotaPolicy> InvokeAsync(
        PersistTenantQuotaPolicyRequest request,
        CancellationToken cancellationToken = default) => runTransaction.InvokeOutcomeAsync<TenantQuotaPolicy>(
        async (transaction, ct) =>
        {
            var filter = QuotaPolicyFilters.ByTenant(request.Tenant.Id);
            var existing = await policies.Find(transaction.Session, filter).FirstOrDefaultAsync(ct);
            var policy = QuotaDomainFactory.CreatePolicy(
                request.Tenant.Id,
                request.Limits,
                request.UpdatedAtUtc,
                existing?.CreatedAtUtc);
            var changes = QuotaAudit.Changes(catalog, existing, policy);
            if (existing is not null && changes.Count == 0)
                return transaction.Commit(existing);

            await policies.ReplaceOneAsync(
                transaction.Session,
                filter,
                policy,
                new ReplaceOptions { IsUpsert = true },
                ct);
            if (changes.Count > 0)
            {
                await appendPlatformAuditRecord(
                    QuotaAudit.PlatformRecord(request.Tenant, changes, request.Actor),
                    transaction.Session,
                    ct);
                await appendTenantAuditRecord(
                    QuotaAudit.TenantRecord(request.Tenant, changes, request.Actor),
                    transaction.Session,
                    ct);
            }

            return transaction.Commit(policy);
        },
        cancellationToken);
}
