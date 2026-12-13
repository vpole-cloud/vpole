// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Tests.Integration.Audit;

/// <summary>
///     Mutating endpoints that may temporarily ship without audit actions or an exemption. Every endpoint is
///     declared since #147, so the list is empty; an entry needs an issue that audits it, and the coverage check
///     fails on stale entries.
/// </summary>
internal static class AuditEndpointAllowlist
{
    public static IReadOnlySet<string> Entries { get; } = new HashSet<string>(StringComparer.Ordinal);
}
