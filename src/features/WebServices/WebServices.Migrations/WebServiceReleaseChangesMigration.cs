// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.WebServices.Migrations;

/// <summary>
///     Lets a release say what it changed, and finds the release of a build. Releases stored before stay as they are:
///     the new field is optional.
/// </summary>
public sealed class WebServiceReleaseChangesMigration : IMigration
{
    public const string BuildIndexName = "IX_WebServiceReleases_Tenant_Service_Build";
    private const string CollectionName = "WebServiceReleases";
    public ObjectId Id => new("6b7a0449b213917a38c38001");
    public string Name => "Web service release changes";
    public string Description => "Allows the changed fields of a release and indexes releases by their source build.";

    public async Task Up(IMongoDatabase database, CancellationToken cancellationToken = default)
    {
        using var descriptions = await database.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", CollectionName) },
            cancellationToken);
        var description = await descriptions.FirstAsync(cancellationToken);
        var validator = description["options"]["validator"].AsBsonDocument.DeepClone().AsBsonDocument;
        validator["$jsonSchema"]["properties"]["Changes"] = new BsonDocument
        {
            ["bsonType"] = "array",
            ["items"] = new BsonDocument
            {
                ["bsonType"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new BsonArray { "Field", "Values" },
                ["properties"] = new BsonDocument
                {
                    ["Field"] = new BsonDocument("bsonType", "string"),
                    ["Values"] = new BsonDocument
                    {
                        ["bsonType"] = new BsonArray { "null", "object" },
                        ["additionalProperties"] = false,
                        ["required"] = new BsonArray { "Before", "After" },
                        ["properties"] = new BsonDocument
                        {
                            ["Before"] = NullableString(),
                            ["After"] = NullableString(),
                        },
                    },
                },
            },
        };
        await database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["collMod"] = CollectionName,
                ["validator"] = validator,
                ["validationLevel"] = "strict",
                ["validationAction"] = "error",
            },
            cancellationToken: cancellationToken);

        await database.GetCollection<BsonDocument>(CollectionName)
            .Indexes
            .CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys
                        .Ascending("TenantId")
                        .Ascending("WebServiceId")
                        .Ascending("Provenance.BuildJobId"),
                    new CreateIndexOptions { Name = BuildIndexName }),
                cancellationToken: cancellationToken);
    }

    private static BsonDocument NullableString() => new("bsonType", new BsonArray { "null", "string" });
}
