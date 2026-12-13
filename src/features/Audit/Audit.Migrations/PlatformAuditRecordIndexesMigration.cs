// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Audit.Migrations;

public sealed class PlatformAuditRecordIndexesMigration : IMigration
{
    public const string CollectionName = "PlatformAuditRecords";
    public const string HistoryIndexName = "IX_PlatformAuditRecords_Time";
    public const string ExpiryIndexName = "TTL_PlatformAuditRecords_ExpiresAt";

    public ObjectId Id => new("6b1dadfd8e41c2a71b151233");
    public string Name => "Platform audit record indexes";

    public string Description => "Creates the history and retention indexes for platform audit records.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        var records = context.GetCollection<BsonDocument>(CollectionName);
        await records.Indexes.CreateManyAsync(
            [
                // The platform history is read in time order; its filters are checked against that order,
                // as in the tenant history.
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys
                        .Descending("OccurredAtUtc")
                        .Descending("_id"),
                    new CreateIndexOptions<BsonDocument> { Name = HistoryIndexName }),
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("ExpiresAtUtc"),
                    new CreateIndexOptions<BsonDocument>
                    {
                        Name = ExpiryIndexName,
                        ExpireAfter = TimeSpan.Zero,
                    }),
            ],
            cancellationToken);
    }
}
