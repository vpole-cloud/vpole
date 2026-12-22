// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ComputeProfiles.Contracts;

/// <summary>
///     Finds a profile by its technical name, whether or not a new workload may select it. The caller must not tell
///     a tenant more about the profile than <see cref="ResolveComputeProfile" /> does.
/// </summary>
public delegate Task<string?> FindComputeProfileId(string technicalName, CancellationToken cancellationToken = default);
