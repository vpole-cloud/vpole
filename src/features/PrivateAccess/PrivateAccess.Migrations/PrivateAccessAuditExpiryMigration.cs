// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.PrivateAccess.Migrations;

/// <summary>Removes Private Access session audit records once their audit retention ends.</summary>
public sealed class PrivateAccessAuditExpiryMigration : IMigration
{
    public const string CollectionName = "PrivateAccessAudit";
    public const string ExpiryIndexName = "TTL_PrivateAccessAudit_ExpiresAt";

    public ObjectId Id => new("6b1e91e28dc487b7ff8946e7");
    public string Name => "Private access audit expiry";
    public string Description => "Expires Private Access session audit records at their ExpiresAtUtc.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) =>
        context.GetCollection<BsonDocument>(CollectionName)
            .Indexes
            .CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("ExpiresAtUtc"),
                    new CreateIndexOptions { Name = ExpiryIndexName, ExpireAfter = TimeSpan.Zero }),
                cancellationToken: cancellationToken);
}
