// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Domain;

namespace Pole.Features.ComputeProfiles.Application;

internal static class ComputeProfilePersistenceGuards
{
    public static void EnsureSameFixedValues(ComputeProfile current, ComputeProfile replacement)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        if (!current.HasSameFixedValues(replacement))
            throw new InvalidOperationException(
                "A compute profile replacement must preserve the values fixed at creation.");
    }
}
