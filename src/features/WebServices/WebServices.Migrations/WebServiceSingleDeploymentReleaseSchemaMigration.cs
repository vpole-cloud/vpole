// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.WebServices.Migrations;

/// <summary>Changes only the validator: existing release documents are not converted.</summary>
public sealed class WebServiceSingleDeploymentReleaseSchemaMigration : IMigration
{
    private const string CollectionName = "WebServiceReleases";
    public ObjectId Id => new("6b780353b213917a38c38001");
    public string Name => "Web service single-deployment release schema validation";
    public string Description => "Requires exactly one deployment in every release and its own outcome.";

    public async Task Up(IMongoDatabase database, CancellationToken cancellationToken = default)
    {
        using var descriptions = await database.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", CollectionName) },
            cancellationToken);
        var description = await descriptions.FirstAsync(cancellationToken);
        var validator = description["options"]["validator"].AsBsonDocument.DeepClone().AsBsonDocument;
        var schema = validator["$jsonSchema"].AsBsonDocument;
        var required = schema["required"].AsBsonArray;
        required.Remove("Deployments");
        required.Add("Deployment");
        var properties = schema["properties"].AsBsonDocument;
        properties.Remove("Deployments");
        properties["Deployment"] = DeploymentSchema();
        properties["Action"] = new BsonDocument(
            "enum",
            new BsonArray
            {
                "Create", "Update", "Redeploy", "Rollback", "ImageTagUpdate", "SourceBuild", "HostnameChanged",
            });
        properties["Outcome"] = new BsonDocument(
            "enum",
            new BsonArray { "Pending", "Succeeded", "Failed", "Superseded" });

        await database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["collMod"] = CollectionName,
                ["validator"] = validator,
                ["validationLevel"] = "strict",
                ["validationAction"] = "error",
            },
            cancellationToken: cancellationToken);
    }

    private static BsonDocument DeploymentSchema() => new()
    {
        ["bsonType"] = "object",
        ["additionalProperties"] = false,
        ["required"] = new BsonArray
        {
            "ResourceDeploymentId", "DeploymentTargetId", "ResourceRevision", "DeploymentGeneration", "Outcome",
            "CompletedAtUtc", "FailureCode", "FailureMessage",
        },
        ["properties"] = new BsonDocument
        {
            ["ResourceDeploymentId"] = new BsonDocument("bsonType", "string"),
            ["DeploymentTargetId"] = new BsonDocument("bsonType", "string"),
            ["ResourceRevision"] = new BsonDocument { ["bsonType"] = "long", ["minimum"] = 1 },
            ["DeploymentGeneration"] = new BsonDocument { ["bsonType"] = "long", ["minimum"] = 1 },
            ["Outcome"] = new BsonDocument("enum", new BsonArray { "Pending", "Succeeded", "Failed" }),
            ["CompletedAtUtc"] = Nullable("date"),
            ["FailureCode"] = Nullable("string"),
            ["FailureMessage"] = Nullable("string"),
        },
    };

    private static BsonDocument Nullable(string type) => new("bsonType", new BsonArray { "null", type });
}
