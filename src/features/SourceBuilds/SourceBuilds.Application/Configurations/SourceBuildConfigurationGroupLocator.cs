// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Domain;

namespace Pole.Features.SourceBuilds.Application.Configurations;

/// <summary>
///     Finds the group of a build configuration the caller can see: the WebService's group, stored when it was created.
///     A configuration outside the read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class SourceBuildConfigurationGroupLocator(
    IMongoCollection<SourceBuildConfiguration> configurations
) : IResourceGroupLocator<SourceBuildConfiguration>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "source-builds.configurations.not-found",
        "Source build configuration not found",
        "configurationId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => configurations
        .Find(SourceBuildConfigurationFilters.VisibleById(scope, resourceId))
        .Project(configuration => (string?)configuration.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}
