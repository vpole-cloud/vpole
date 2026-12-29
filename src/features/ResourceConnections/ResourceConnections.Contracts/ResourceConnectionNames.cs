// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceConnections.Contracts;

/// <summary>
///     The names, by ID, of those connections that the caller may read. One that is gone and one with an end in a group
///     that they cannot read are both left out, so the answer does not tell them apart.
/// </summary>
public delegate Task<IReadOnlyDictionary<string, string>> LoadReadableConnectionNames(
    string tenantId,
    IReadOnlyCollection<string> connectionIds,
    CancellationToken cancellationToken);
