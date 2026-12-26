// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.SourceBuilds.Migrations;

/// <summary>
///     Reads the builds of one WebService newest first from any position. The ID orders builds of the same moment, so no
///     page repeats or skips one. It replaces the index that ended with the time.
/// </summary>
public sealed class SourceBuildJobHistoryIndexMigration : IMigration
{
    public const string IndexName = "IX_SourceBuildJobs_Tenant_WebService_CreatedAt_Id";
    private const string ReplacedIndexName = "IX_SourceBuildJobs_Tenant_WebService_CreatedAt";

    public ObjectId Id => new("6b7a0449b213917a38c38002");
    public string Name => "Source build job position index";
    public string Description => "Back build history of one web service that continues from a position.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        var indexes = context.GetCollection<BsonDocument>("SourceBuildJobs").Indexes;
        await indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("TenantId")
                    .Ascending("WebServiceId")
                    .Descending("CreatedAtUtc")
                    .Descending("_id"),
                new CreateIndexOptions { Name = IndexName }),
            cancellationToken: cancellationToken);
        using var existing = await indexes.ListAsync(cancellationToken);
        if ((await existing.ToListAsync(cancellationToken)).Any(index => index["name"] == ReplacedIndexName))
            await indexes.DropOneAsync(ReplacedIndexName, cancellationToken);
    }
}
