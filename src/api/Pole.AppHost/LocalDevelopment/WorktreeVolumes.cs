// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;

namespace Pole.AppHost.LocalDevelopment;

/// <summary>
///     Names persistent local-development volumes per worktree.
/// </summary>
/// <remarks>
///     Aspire suffixes persistent container names with a hash of the AppHost project path. Volumes use the same
///     hash, so separate worktrees never share local data or replica-set state.
/// </remarks>
internal static class WorktreeVolumes
{
    public static string DataVolumeName(IDistributedApplicationBuilder builder, string resourceName)
    {
        var appHostPathHash = builder.Configuration["AppHost:PathSha256"];
        if (string.IsNullOrWhiteSpace(appHostPathHash) || appHostPathHash.Length < 8)
            throw new InvalidOperationException(
                "Aspire did not provide the AppHost path hash required to isolate local volumes per worktree.");

        return $"{resourceName}-{appHostPathHash[..8].ToLowerInvariant()}-data";
    }
}
