// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Audit.Migrations;

public sealed class TenantAuditRecordIndexesMigration : IMigration
{
    public const string CollectionName = "TenantAuditRecords";
    public const string TenantHistoryIndexName = "IX_TenantAuditRecords_Tenant_Time";
    public const string ResourceTimelineIndexName = "IX_TenantAuditRecords_Tenant_Subject_Time";
    public const string ExpiryIndexName = "TTL_TenantAuditRecords_ExpiresAt";

    public ObjectId Id => new("6b18f2daa34cf6f8826fbaed");
    public string Name => "Tenant audit record indexes";

    public string Description =>
        "Creates tenant history, resource timeline and retention indexes for tenant audit records.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        var records = context.GetCollection<BsonDocument>(CollectionName);
        await records.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys
                        .Ascending("TenantId")
                        .Descending("OccurredAtUtc")
                        .Descending("_id"),
                    new CreateIndexOptions<BsonDocument> { Name = TenantHistoryIndexName }),
                // Both subject keys come from the same array, so an $elemMatch on type and ID uses
                // index bounds for one element instead of matching type and ID on different subjects.
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys
                        .Ascending("TenantId")
                        .Ascending("Subjects.Type")
                        .Ascending("Subjects.Id")
                        .Descending("OccurredAtUtc")
                        .Descending("_id"),
                    new CreateIndexOptions<BsonDocument> { Name = ResourceTimelineIndexName }),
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
