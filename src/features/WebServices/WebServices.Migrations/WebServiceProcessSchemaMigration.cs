// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.WebServices.Migrations;

public sealed class WebServiceProcessSchemaMigration : IMigration
{
    public ObjectId Id => new("6b7c0428b213917a38c38001");
    public string Name => "Command, arguments and user of a web service";
    public string Description => "Lets a web service replace the entrypoint, the arguments and the user of its image.";

    public async Task Up(IMongoDatabase database, CancellationToken cancellationToken = default)
    {
        using var descriptions = await database.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", "WebServices") },
            cancellationToken);
        var description = await descriptions.FirstAsync(cancellationToken);
        var validator = description["options"]["validator"].AsBsonDocument.DeepClone().AsBsonDocument;
        // They are not required, so a service that was stored before stays valid.
        var spec = validator["$jsonSchema"]["properties"]["Spec"]["properties"].AsBsonDocument;
        spec["Command"] = Nullable(Arguments());
        spec["Args"] = Nullable(Arguments());
        spec["UserId"] = Nullable(new BsonDocument { ["bsonType"] = "int", ["minimum"] = 1 });
        await database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["collMod"] = "WebServices",
                ["validator"] = validator,
                ["validationLevel"] = "strict",
                ["validationAction"] = "error",
            },
            cancellationToken: cancellationToken);
    }

    private static BsonDocument Arguments() => new()
    {
        ["bsonType"] = "object",
        ["additionalProperties"] = false,
        ["required"] = new BsonArray { "Values" },
        ["properties"] = new BsonDocument(
            "Values",
            new BsonDocument
            {
                ["bsonType"] = "array",
                ["minItems"] = 1,
                ["maxItems"] = 64,
                ["items"] = new BsonDocument { ["bsonType"] = "string", ["maxLength"] = 1024 },
            }),
    };

    private static BsonDocument Nullable(BsonDocument schema) => new()
    {
        ["oneOf"] = new BsonArray { new BsonDocument("bsonType", "null"), schema },
    };
}
