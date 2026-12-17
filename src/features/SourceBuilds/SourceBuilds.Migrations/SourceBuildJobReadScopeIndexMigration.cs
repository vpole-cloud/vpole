// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.SourceBuilds.Migrations;

/// <summary>
///     Serves build history pages and totals for callers who see only some groups. Each selected group is read newest
///     first and the groups are merged, so a page fetches only the jobs it returns and the total reads only index keys.
/// </summary>
public sealed class SourceBuildJobReadScopeIndexMigration : IMigration
{
    public const string IndexName = "IX_SourceBuildJobs_Tenant_Group_CreatedAt";

    public ObjectId Id => new("6b760139b213917a38c38003");
    public string Name => "Source build job read-scope history index";

    public string Description => "Back resource-group scoped build history pages ordered by creation time.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("SourceBuildJobs")
        .Indexes
        .CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("TenantId")
                    .Ascending("ResourceGroupId")
                    .Descending("CreatedAtUtc"),
                new CreateIndexOptions { Name = IndexName }),
            cancellationToken: cancellationToken);
}
