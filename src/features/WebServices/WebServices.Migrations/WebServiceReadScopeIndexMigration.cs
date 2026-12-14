// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.WebServices.Migrations;

public sealed class WebServiceReadScopeIndexMigration : IMigration
{
    public ObjectId Id => new("6b740136b213917a38c38001");
    public string Name => "WebServices read-scope list index";

    public string Description =>
        "Backs tenant and resource-group scoped pages and totals ordered by name. The collated technical-name " +
        "index cannot serve these uncollated queries.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("WebServices")
        .Indexes
        .CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("TenantId")
                    .Ascending("ResourceGroupId")
                    .Ascending("Name")
                    .Ascending("_id"),
                new CreateIndexOptions { Name = "IX_WebServices_Tenant_Group_Name" }),
            cancellationToken: cancellationToken);
}
