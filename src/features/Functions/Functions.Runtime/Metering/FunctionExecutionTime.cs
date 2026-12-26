// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Functions.Protocol;

namespace Pole.Features.Functions.Runtime.Metering;

internal static class FunctionExecutionTime
{
    /// <summary>
    ///     The time that the pod reports, but never more than <paramref name="seenByServer" />: the time from just before
    ///     the server sent Execute until it had this status. That contains the whole attempt, so it never shortens the
    ///     report of a correct clock. It also counts when the reported end is missing or before the start.
    /// </summary>
    public static long InMilliseconds(CompletedFunctionAttemptStatus completed, TimeSpan seenByServer)
    {
        var reported = completed.CompletedAtUtc - completed.StartedAtUtc;
        var counted = reported >= TimeSpan.Zero && reported < seenByServer ? reported : seenByServer;
        return (long)counted.TotalMilliseconds;
    }
}
