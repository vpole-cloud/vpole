// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Contracts;

/// <summary>
///     The platform audit actions owned by one feature. Register one instance per feature as a singleton.
///     Every action ID must start with <c>{Namespace}.</c>; startup rejects duplicate namespaces and IDs.
///     Platform actions are registered separately from tenant actions and have no visibility: only platform
///     administrators read platform records.
/// </summary>
public sealed record PlatformAuditActions(
    string Namespace,
    IReadOnlyList<PlatformAuditAction> Actions
);

/// <summary>
///     One action. <paramref name="ValueFields" /> names the changed fields whose values may be stored;
///     other changed fields are recorded by name only.
/// </summary>
public sealed record PlatformAuditAction(
    string Id,
    IReadOnlyList<string> ValueFields
);
