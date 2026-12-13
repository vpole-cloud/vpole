// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Features.Audit.Contracts;

/// <summary>
///     Appends one platform audit record in the caller-owned MongoDB transaction, so that the record commits
///     or rolls back with the change it describes. Call it once from the workflow that accepts a platform
///     command, only when the command changes state. Platform records are read only by platform
///     administrators; a change that a tenant must also see appends a tenant record in the same transaction.
///     An unregistered action, a value for a field the action does not allow, a subject in a resource group or
///     a session without a transaction is a programming error and throws.
/// </summary>
public delegate Task AppendPlatformAuditRecord(
    AppendPlatformAuditRecordRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>
///     A platform record to append. The first subject is the primary one; subjects have no resource group.
/// </summary>
public sealed record AppendPlatformAuditRecordRequest(
    string ActionId,
    AuditActor Actor,
    IReadOnlyList<AuditSubject> Subjects,
    IReadOnlyList<AuditChange> Changes
);
