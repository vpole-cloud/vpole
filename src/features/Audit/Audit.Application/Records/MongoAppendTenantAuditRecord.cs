// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Observability;

namespace Pole.Features.Audit.Application.Records;

internal sealed class MongoAppendTenantAuditRecord(
    IMongoCollection<TenantAuditRecord> records,
    TenantAuditActionCatalog catalog,
    AuditSettings settings,
    TimeProvider timeProvider,
    AuditRequestContextReader requestContext
)
{
    public Task InvokeAsync(
        AppendTenantAuditRecordRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        RequireTransaction(session);
        return records.InsertOneAsync(session, Create(request), cancellationToken: cancellationToken);
    }

    public Task InvokeManyAsync(
        IReadOnlyList<AppendTenantAuditRecordRequest> requests,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        RequireTransaction(session);
        // Every record is validated before anything is written.
        var created = requests.Select(Create).ToArray();
        return created.Length == 0
            ? Task.CompletedTask
            : records.InsertManyAsync(
                session,
                created,
                new InsertManyOptions { IsOrdered = true },
                cancellationToken);
    }

    private static void RequireTransaction(IClientSessionHandle session)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A tenant audit record must be appended inside a transaction.");
    }

    private TenantAuditRecord Create(AppendTenantAuditRecordRequest request)
    {
        var action = catalog.Resolve(request.ActionId);
        var occurredAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        return TenantAuditRecordFactory.Create(
            request,
            action,
            new AuditRecordStamp(
                ObjectId.GenerateNewId().ToString(),
                occurredAtUtc,
                occurredAtUtc.AddDays(settings.RetentionDays),
                TraceContext.CurrentTraceId,
                TraceContext.CurrentCorrelationId,
                requestContext.Read(request.Actor)));
    }
}
