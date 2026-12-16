// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Audit.Application.Reads;

/// <summary>
///     One page of a tenant's audit records, newest first. Records restricted to administrators are
///     included only when <paramref name="IncludeAdministratorRecords" /> is set. <paramref name="Scope" /> is the
///     tenant and the groups the reader may see: a resource timeline needs its subject in them, and every returned
///     subject outside them is hidden.
/// </summary>
public sealed record AuditRecordPageQuery(
    TenantReadScope Scope,
    AuditRecordSelection Selection,
    bool IncludeAdministratorRecords,
    AuditRecordCursor? After,
    int PageSize
);

public closed record AuditRecordSelection;

/// <summary>The whole history, optionally narrowed. <paramref name="ToUtc" /> is exclusive.</summary>
public sealed record HistorySelection(
    DateTime? FromUtc,
    DateTime? ToUtc,
    AuditActorFilter? Actor,
    string? SubjectType
) : AuditRecordSelection;

/// <summary>
///     One page of platform audit records, newest first. Platform records have no tenant and no visibility:
///     every platform administrator reads all of them.
/// </summary>
public sealed record PlatformAuditRecordPageQuery(
    HistorySelection Selection,
    AuditRecordCursor? After,
    int PageSize
);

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
