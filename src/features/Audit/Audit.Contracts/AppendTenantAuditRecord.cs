// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Features.Audit.Contracts;

/// <summary>
///     Appends one tenant audit record in the caller-owned MongoDB transaction, so that the record commits
///     or rolls back with the change it describes. Call it once from the workflow that accepts a command,
///     only when the command changes state. An unregistered action, a value for a field the action does
///     not allow, or a session without a transaction is a programming error and throws.
/// </summary>
public delegate Task AppendTenantAuditRecord(
    AppendTenantAuditRecordRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>
///     Appends several tenant audit records, such as one per grant of a batch, with one write in the caller-owned
///     transaction. The rules of <see cref="AppendTenantAuditRecord" /> apply to each record; an empty list writes
///     nothing.
/// </summary>
public delegate Task AppendTenantAuditRecords(
    IReadOnlyList<AppendTenantAuditRecordRequest> requests,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>A record to append. The first subject is the primary one.</summary>
public sealed record AppendTenantAuditRecordRequest(
    string TenantId,
    string ActionId,
    AuditActor Actor,
    IReadOnlyList<AuditSubject> Subjects,
    IReadOnlyList<AuditChange> Changes
);

/// <summary>
///     A resource the record describes, with its current name and optional resource group. A resource that belongs to
///     several groups, such as a connection between resources of two groups, names its other groups in
///     <see cref="AdditionalResourceGroupIds" />: a reader sees the subject only when every one of its groups is visible.
/// </summary>
public sealed record AuditSubject(
    string Type,
    string Id,
    string Name,
    string? ResourceGroupId,
    IReadOnlyList<string>? AdditionalResourceGroupIds = null
);

/// <summary>
///     A changed field. Pass <see cref="Values" /> only for fields the action allows; never pass secrets,
///     tokens, credentials or environment variables.
/// </summary>
public sealed record AuditChange(
    string Field,
    AuditChangeValues? Values
)
{
    public static AuditChange Named(string field) => new(field, null);

    public static AuditChange WithValues(
        string field,
        string? before,
        string? after) => new(field, new AuditChangeValues(before, after));
}

/// <summary>Values of a changed field. A missing value means the field was added or removed.</summary>
public sealed record AuditChangeValues(
    string? Before,
    string? After
);

/// <summary>Who caused the change. Pass it explicitly through shared workflows.</summary>
public closed record AuditActor;

/// <summary>A signed-in user. The email is optional.</summary>
public sealed record AuditUserActor(
    string UserId,
    string? Email
) : AuditActor;

/// <summary>A non-user credential, such as a deployment token. Never pass the secret itself.</summary>
public sealed record AuditCredentialActor(
    string CredentialType,
    string CredentialId,
    string Name
) : AuditActor;

/// <summary>Automation such as a GitOps source or a source build, optionally requested by a user.</summary>
public sealed record AuditAutomationActor(
    string SourceType,
    string SourceId,
    string? RunId,
    AuditUserActor? RequestedBy
) : AuditActor;

/// <summary>A vPole component acting without a user or credential.</summary>
public sealed record AuditSystemActor(
    string Component
) : AuditActor;
