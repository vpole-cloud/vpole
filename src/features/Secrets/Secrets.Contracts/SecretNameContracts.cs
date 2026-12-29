// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Secrets.Contracts;

/// <summary>
///     The names of the tenant's Secrets among the given IDs; other IDs are absent. The names are for readers who may
///     read Secrets in the group of the consumer: this does not check the caller's permission.
/// </summary>
public delegate Task<IReadOnlyDictionary<string, string>> LoadSecretNames(
    string tenantId,
    IReadOnlyCollection<string> secretIds,
    CancellationToken cancellationToken = default);
