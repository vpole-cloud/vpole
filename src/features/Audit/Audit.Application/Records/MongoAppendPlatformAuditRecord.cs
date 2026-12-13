// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Observability;

namespace Pole.Features.Audit.Application.Records;

internal sealed class MongoAppendPlatformAuditRecord(
    IMongoCollection<PlatformAuditRecord> records,
    PlatformAuditActionCatalog catalog,
    AuditSettings settings,
    TimeProvider timeProvider,
    AuditRequestContextReader requestContext
)
{
    public Task InvokeAsync(
        AppendPlatformAuditRecordRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A platform audit record must be appended inside a transaction.");

        var action = catalog.Resolve(request.ActionId);
        var occurredAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        var record = PlatformAuditRecordFactory.Create(
            request,
            action,
            new AuditRecordStamp(
                ObjectId.GenerateNewId().ToString(),
                occurredAtUtc,
                occurredAtUtc.AddDays(settings.RetentionDays),
                TraceContext.CurrentTraceId,
                TraceContext.CurrentCorrelationId,
                requestContext.Read(request.Actor)));
        return records.InsertOneAsync(session, record, cancellationToken: cancellationToken);
    }
}
