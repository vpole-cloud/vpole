// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Domain;

namespace Pole.Features.SourceBuilds.Application.Configurations;

/// <summary>The configurations in <paramref name="scope" />: the read scope of the caller's list permission.</summary>
public delegate Task<IReadOnlyList<SourceBuildConfiguration>> LoadSourceBuildConfigurations(
    TenantReadScope scope,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadSourceBuildConfigurations(
    IMongoCollection<SourceBuildConfiguration> configurations
)
{
    public async Task<IReadOnlyList<SourceBuildConfiguration>> InvokeAsync(
        TenantReadScope scope,
        CancellationToken cancellationToken = default) => await configurations
        .Find(SourceBuildConfigurationFilters.ForList(scope))
        .SortBy(item => item.CreatedAtUtc)
        .ToListAsync(cancellationToken);
}
