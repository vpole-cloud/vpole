// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.DeploymentTargets.Migrations;

/// <summary>Lets the collection hold at most one target, whoever writes it.</summary>
/// <remarks>
///     No document has the indexed field, and MongoDB indexes a missing field as null. A second document is therefore
///     always a duplicate. Do not add the field to a document: each value would allow one more target.
/// </remarks>
public sealed class OnlyDeploymentTargetMigration : IMigration
{
    private const string FieldThatNoTargetHas = "OnlyTarget";

    public ObjectId Id => new("6b790357b213917a38c38001");
    public string Name => "Only deployment target";
    public string Description => "Refuses a second deployment target: an installation manages one cluster.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        var targets = context.GetCollection<BsonDocument>("DeploymentTargets");
        var count = await targets.CountDocumentsAsync(
            Builders<BsonDocument>.Filter.Empty,
            cancellationToken: cancellationToken);
        if (count > 1)
            throw new InvalidOperationException(
                $"This installation has {count} deployment targets, but vPole now manages exactly one cluster. " +
                "There is no conversion: install this version with an empty database.");

        await targets.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending(FieldThatNoTargetHas),
                new CreateIndexOptions { Unique = true, Name = "UX_DeploymentTargets_OnlyTarget" }),
            cancellationToken: cancellationToken);
    }
}
