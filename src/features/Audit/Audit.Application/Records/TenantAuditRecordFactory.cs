// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

/// <summary>Turns a tenant append request into a stored record; see <see cref="AuditRecordParts" />.</summary>
internal static class TenantAuditRecordFactory
{
    public static TenantAuditRecord Create(
        AppendTenantAuditRecordRequest request,
        RegisteredTenantAuditAction action,
        AuditRecordStamp stamp)
    {
        if (!AuditIdentifiers.IsIdentifier(request.TenantId))
            throw AuditRecordParts.Invalid(action, "requires a tenant ID.");

        return new TenantAuditRecord(
            stamp.Id,
            request.TenantId,
            action.Id,
            stamp.OccurredAtUtc,
            stamp.ExpiresAtUtc,
            stamp.TraceId,
            stamp.CorrelationId,
            AuditRecordParts.Subjects(request.Subjects, action),
            AuditRecordParts.Actor(request.Actor, action),
            action.Visibility,
            AuditRecordParts.Changes(request.Changes, action),
            stamp.RequestContext);
    }
}
