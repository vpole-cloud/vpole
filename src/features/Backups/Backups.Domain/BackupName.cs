// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Backups.Domain;

/// <summary>The one name rule of a backup destination and a backup policy: a technical name of at most 30 characters.</summary>
public static class BackupName
{
    public const int MaximumLength = 30;

    public static bool IsValid(string? value) =>
        ResourceTechnicalName.IsValid(value) && value is { Length: <= MaximumLength };
}
