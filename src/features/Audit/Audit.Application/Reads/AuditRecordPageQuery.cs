// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Application.Reads;

/// <summary>
///     One page of a tenant's audit records, newest first. Records restricted to administrators are
///     included only when <paramref name="IncludeAdministratorRecords" /> is set.
/// </summary>
public sealed record AuditRecordPageQuery(
    string TenantId,
    AuditRecordSelection Selection,
    bool IncludeAdministratorRecords,
    AuditRecordCursor? After,
    int PageSize
);

public closed record AuditRecordSelection;

/// <summary>The whole tenant history. <paramref name="ToUtc" /> is exclusive.</summary>
public sealed record TenantHistorySelection(
    DateTime? FromUtc,
    DateTime? ToUtc,
    AuditActorFilter? Actor,
    string? SubjectType
) : AuditRecordSelection;

/// <summary>Records with a subject of this type and ID.</summary>
public sealed record ResourceTimelineSelection(
    string Type,
    string Id
) : AuditRecordSelection;

/// <summary>Records by actors of one kind, optionally one actor: a user, credential, source or component ID.</summary>
public sealed record AuditActorFilter(
    AuditActorKind Kind,
    string? Id
);

public enum AuditActorKind
{
    User,
    Credential,
    Automation,
    System,
}
