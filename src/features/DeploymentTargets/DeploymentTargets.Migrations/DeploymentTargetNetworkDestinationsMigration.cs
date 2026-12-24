// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.DeploymentTargets.Migrations;

/// <summary>Adds an empty destination list to targets stored before network destinations existed.</summary>
public sealed class DeploymentTargetNetworkDestinationsMigration : IMigration
{
    private const string Field = "WorkloadConfiguration.NetworkDestinations";

    public ObjectId Id => new("6b780000b213917a38c38001");
    public string Name => "Deployment target network destinations";
    public string Description => "Adds an empty network destination list to existing deployment targets.";

    public Task Up(IMongoDatabase context, CancellationToken cancellationToken = default) => context
        .GetCollection<BsonDocument>("DeploymentTargets")
        .UpdateManyAsync(
            Builders<BsonDocument>.Filter.Exists(Field, false),
            Builders<BsonDocument>.Update.Set($"{Field}.Entries", new BsonDocument()),
            cancellationToken: cancellationToken);
}
