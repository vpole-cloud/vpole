// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

/// <summary>
///     Turns a platform append request into a stored record; see <see cref="AuditRecordParts" />. Platform
///     resources belong to no resource group, so a subject with a group is a caller bug.
/// </summary>
internal static class PlatformAuditRecordFactory
{
    public static PlatformAuditRecord Create(
        AppendPlatformAuditRecordRequest request,
        RegisteredPlatformAuditAction action,
        AuditRecordStamp stamp)
    {
        if (request.Subjects.Any(subject => subject.ResourceGroupId is not null ||
                subject.AdditionalResourceGroupIds is { Count: > 0 }))
            throw AuditRecordParts.Invalid(action, "has a subject in a resource group.");

        return new PlatformAuditRecord(
            stamp.Id,
            action.Id,
            stamp.OccurredAtUtc,
            stamp.ExpiresAtUtc,
            stamp.TraceId,
            stamp.CorrelationId,
            AuditRecordParts.Subjects(request.Subjects, action),
            AuditRecordParts.Actor(request.Actor, action),
            AuditRecordParts.Changes(request.Changes, action),
            stamp.RequestContext);
    }
}
