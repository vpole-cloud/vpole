// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Defaults;

/// <summary>The profiles that stopped being the default, before and after.</summary>
internal sealed record StorageProfileDefaultsDemoted(
    IReadOnlyList<(StorageProfile Before, StorageProfile After)> Profiles
);

internal union DemoteStorageProfileDefaultsOutcome(StorageProfileDefaultsDemoted, StorageProfileRevisionConflict);

internal static class StorageProfileDefaultPersistence
{
    internal const int DefaultDemotionBatchSize = 128;

    public static async Task<DemoteStorageProfileDefaultsOutcome> DemoteOtherDefaultsAsync(
        IMongoCollection<StorageProfile> storageProfiles,
        StorageProfileHistory history,
        IClientSessionHandle session,
        string? exceptProfileId,
        DateTime updatedAtUtc,
        CancellationToken cancellationToken)
    {
        var filter = exceptProfileId is null
            ? StorageProfileFilters.Default()
            : StorageProfileFilters.OtherDefaultsExcept(exceptProfileId);
        var demoted = new List<(StorageProfile Before, StorageProfile After)>();
        while (true)
        {
            var defaults = await storageProfiles.Find(session, filter)
                .SortBy(profile => profile.Id)
                .Limit(DefaultDemotionBatchSize)
                .ToListAsync(cancellationToken);
            if (defaults.Count == 0)
                break;

            var replacements = defaults.Select(current => current with
                {
                    IsDefault = false,
                    Revision = checked(current.Revision + 1),
                    UpdatedAtUtc = current.UpdatedAtUtc > updatedAtUtc ? current.UpdatedAtUtc : updatedAtUtc,
                })
                .ToArray();
            var writes = defaults.Zip(
                    replacements,
                    (current, replacement) => (WriteModel<StorageProfile>)new ReplaceOneModel<StorageProfile>(
                        StorageProfileFilters.AtSnapshot(current),
                        replacement))
                .ToArray();
            var result = await storageProfiles.BulkWriteAsync(session, writes, cancellationToken: cancellationToken);
            if (result.MatchedCount != defaults.Count)
                return new StorageProfileRevisionConflict(exceptProfileId ?? defaults[0].Id);

            await history.StoreManyAsync(defaults.Concat(replacements).ToArray(), session, cancellationToken);
            demoted.AddRange(defaults.Zip(replacements));
            if (defaults.Count < DefaultDemotionBatchSize)
                break;
        }

        return new StorageProfileDefaultsDemoted(demoted);
    }
}
