// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Secrets.Migrations;

public sealed class SecretBindingNameIndexMigration : IMigration
{
    private const string BindingName = "Bindings.Name";

    public ObjectId Id => new("6b3090c2b291b17648c00349");

    public string Name => "Secret binding name index";

    public string Description => "Makes the name of a Secret binding unique within the tenant.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("Secrets")
        .Indexes
        .CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId").Ascending(BindingName),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "UX_Secrets_Tenant_BindingName",
                    Unique = true,
                    // Secrets without bindings would otherwise share one empty index entry in a tenant.
                    PartialFilterExpression = Builders<BsonDocument>.Filter.Type(BindingName, BsonType.String),
                }),
            cancellationToken: cancellationToken);
}
