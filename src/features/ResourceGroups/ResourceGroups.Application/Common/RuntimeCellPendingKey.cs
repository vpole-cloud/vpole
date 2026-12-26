// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceGroups.Application.Common;

public static class RuntimeCellPendingKey
{
    public static string Reconciliation(string runtimeCellId, long generation) =>
        Create(runtimeCellId, generation, "reconciliation");

    /// <summary>
    ///     A verification keeps its generation, so each retry needs its own key: the request of the failed attempt can
    ///     still be pending when the next one is written.
    /// </summary>
    public static string Verification(
        string runtimeCellId,
        long generation,
        int failedAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(failedAttempts);
        return failedAttempts == 0
            ? Reconciliation(runtimeCellId, generation)
            : $"{Reconciliation(runtimeCellId, generation)}:retry:{failedAttempts}";
    }

    public static string Deletion(string runtimeCellId, long generation) =>
        Create(runtimeCellId, generation, "deletion");

    public static string DeletionCheck(
        string runtimeCellId,
        long generation,
        long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 0);
        return sequence == 0
            ? Deletion(runtimeCellId, generation)
            : $"{Deletion(runtimeCellId, generation)}:check:{sequence}";
    }

    private static string Create(
        string runtimeCellId,
        long generation,
        string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeCellId);
        ArgumentOutOfRangeException.ThrowIfLessThan(generation, 1);

        return $"runtime-cell:{runtimeCellId}:{generation}:{operation}";
    }
}
