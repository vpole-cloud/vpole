// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Functions.Migrations;

/// <summary>Removes finished timer invocations once their retention ends.</summary>
public sealed class FunctionInvocationExpiryMigration : IMigration
{
    public const string CollectionName = "FunctionInvocations";
    public const string ExpiryIndexName = "TTL_FunctionInvocations_ExpiresAt";

    public ObjectId Id => new("6b790361b213917a38c38001");
    public string Name => "Function invocation expiry";
    public string Description => "Expires finished timer invocations at their ExpiresAtUtc.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) =>
        context.GetCollection<BsonDocument>(CollectionName)
            .Indexes
            .CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("ExpiresAtUtc"),
                    new CreateIndexOptions { Name = ExpiryIndexName, ExpireAfter = TimeSpan.Zero }),
                cancellationToken: cancellationToken);
}
