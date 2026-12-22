// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.ResourceDeployments.Migrations;

public sealed class ResourceDeploymentComputeProfileIndexMigration : IMigration
{
    public ObjectId Id => new("6a700005b213917a38c38005");

    public string Name => "Resource deployment compute profile references";

    public string Description =>
        "Indexes resolved compute profile references used to delete a compute profile or its target mapping safely.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        var deployments = context.GetCollection<BsonDocument>("ResourceDeployments");
        return deployments.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("ResolvedPlacement.Compute.ComputeProfileId")
                    .Ascending("ResolvedPlacement.DeploymentTargetId"),
                new CreateIndexOptions
                {
                    Name = "IX_ResourceDeployments_ComputeProfile",
                }),
            cancellationToken: cancellationToken);
    }
}
