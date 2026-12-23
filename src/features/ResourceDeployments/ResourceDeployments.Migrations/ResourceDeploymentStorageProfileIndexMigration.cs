// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.ResourceDeployments.Migrations;

public sealed class ResourceDeploymentStorageProfileIndexMigration : IMigration
{
    public ObjectId Id => new("6b770191b213917a38c38001");

    public string Name => "Resource deployment storage profile references";

    public string Description =>
        "Indexes resolved storage profile references used to delete a storage profile or its target mapping safely.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        var deployments = context.GetCollection<BsonDocument>("ResourceDeployments");
        return deployments.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("ResolvedPlacement.Storage.StorageProfileId")
                    .Ascending("ResolvedPlacement.DeploymentTargetId"),
                new CreateIndexOptions
                {
                    Name = "IX_ResourceDeployments_StorageProfile",
                }),
            cancellationToken: cancellationToken);
    }
}
