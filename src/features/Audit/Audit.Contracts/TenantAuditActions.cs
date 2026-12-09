// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Contracts;

/// <summary>Who may read records of an action on a resource timeline.</summary>
public enum AuditVisibility
{
    /// <summary>Anyone who can read every subject of the record.</summary>
    ResourceReaders,

    /// <summary>Only tenant Admins and Owners.</summary>
    Administrators,
}

/// <summary>
///     The tenant audit actions owned by one feature. Register one instance per feature as a singleton.
///     Every action ID must start with <c>{Namespace}.</c>; startup rejects duplicate namespaces and IDs.
/// </summary>
public sealed record TenantAuditActions(
    string Namespace,
    IReadOnlyList<TenantAuditAction> Actions
);

/// <summary>
///     One action. <paramref name="ValueFields" /> names the changed fields whose values may be stored;
///     other changed fields are recorded by name only.
/// </summary>
public sealed record TenantAuditAction(
    string Id,
    AuditVisibility Visibility,
    IReadOnlyList<string> ValueFields
);
