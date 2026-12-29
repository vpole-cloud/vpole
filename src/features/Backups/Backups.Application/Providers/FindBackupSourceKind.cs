// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Backups.Contracts;

namespace Pole.Features.Backups.Application.Providers;

/// <summary>What a manifest may use of a kind of database that can be backed up.</summary>
internal sealed record BackupSourceKind(
    string ResourceType,
    Func<BackupSchedule, ValidateBackupScheduleOutcome> ValidateSchedule
);

/// <summary>
///     Finds a kind of database by its name in a manifest. The declarations get this and not the providers, which can also
///     start and restore backups.
/// </summary>
internal sealed class FindBackupSourceKind(
    IEnumerable<IBackupProvider> providers
)
{
    private readonly Dictionary<string, BackupSourceKind> _kinds = providers.ToDictionary(
        provider => provider.DeclarationKind,
        provider => new BackupSourceKind(provider.ResourceType, provider.ValidateSchedule),
        StringComparer.Ordinal);

    public BackupSourceKind? Find(string? kind) => kind is null ? null : _kinds.GetValueOrDefault(kind);
}
