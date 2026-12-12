// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Mongo;
using Pole.Features.ComputeProfiles.Domain;

namespace Pole.Features.ComputeProfiles.Application.Defaults;

/// <summary>The profiles that stopped being the default, before and after.</summary>
internal sealed record ComputeProfileDefaultsDemoted(
    IReadOnlyList<(ComputeProfile Before, ComputeProfile After)> Profiles
);

internal union DemoteComputeProfileDefaultsOutcome(ComputeProfileDefaultsDemoted, ComputeProfileRevisionConflict);

internal static class ComputeProfileDefaultPersistence
{
    // Also bounds recovery of legacy catalogs before the unique-default index is installed.
    internal const int DefaultDemotionBatchSize = 128;

    public static async Task<DemoteComputeProfileDefaultsOutcome> DemoteOtherDefaultsAsync(
        IMongoCollection<ComputeProfile> computeProfiles,
        ComputeProfileHistory history,
        IClientSessionHandle session,
        string? exceptProfileId,
        DateTime updatedAtUtc,
        CancellationToken cancellationToken)
    {
        var filter = exceptProfileId is null
            ? ComputeProfileFilters.Default()
            : ComputeProfileFilters.OtherDefaultsExcept(exceptProfileId);
        var demoted = new List<(ComputeProfile Before, ComputeProfile After)>();
        while (true)
        {
            var defaults = await computeProfiles.Find(session, filter)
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
                    (current, replacement) => (WriteModel<ComputeProfile>)new ReplaceOneModel<ComputeProfile>(
                        ComputeProfileFilters.AtSnapshot(current),
                        replacement))
                .ToArray();
            var result = await computeProfiles.BulkWriteAsync(session, writes, cancellationToken: cancellationToken);
            if (result.MatchedCount != defaults.Count)
                return new ComputeProfileRevisionConflict(exceptProfileId ?? defaults[0].Id);
            await history.StoreManyAsync(defaults.Concat(replacements).ToArray(), session, cancellationToken);
            demoted.AddRange(defaults.Zip(replacements));
            if (defaults.Count < DefaultDemotionBatchSize)
                break;
        }

        return new ComputeProfileDefaultsDemoted(demoted);
    }
}
