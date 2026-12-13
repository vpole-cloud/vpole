// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Audit.Contracts;

/// <summary>
///     When a record written at <paramref name="occurredAtUtc" /> expires under the audit log's retention
///     (<c>Audit:RetentionDays</c>). Features that keep their own audit trail use it, so every audit record follows
///     one retention setting.
/// </summary>
public delegate DateTime AuditRecordExpiry(DateTime occurredAtUtc);
