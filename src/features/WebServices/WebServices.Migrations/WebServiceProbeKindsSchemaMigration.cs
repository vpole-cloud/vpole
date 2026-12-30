// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.WebServices.Migrations;

public sealed class WebServiceProbeKindsSchemaMigration : IMigration
{
    private static BsonDocument Port => Text(maximumLength: 5);

    public ObjectId Id => new("6b7c0427b213917a38c38001");
    public string Name => "Optional probes of three kinds";
    public string Description => "Lets a web service check itself over HTTP, over TCP, with a command or not at all.";

    public async Task Up(IMongoDatabase database, CancellationToken cancellationToken = default)
    {
        using var descriptions = await database.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", "WebServices") },
            cancellationToken);
        var description = await descriptions.FirstAsync(cancellationToken);
        var validator = description["options"]["validator"].AsBsonDocument.DeepClone().AsBsonDocument;
        validator["$jsonSchema"]["properties"]["Spec"]["properties"]["Probes"] = Closed(
            ("Startup", Nullable(Probe())),
            ("Liveness", Nullable(Probe())),
            ("Readiness", Nullable(Probe())));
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

    private static BsonDocument Probe() => Closed(
        ("Action",
            new BsonDocument
            {
                ["oneOf"] = new BsonArray
                {
                    Action("HttpProbe", ("Path", Text(maximumLength: 200)), ("Port", Port)),
                    Action("TcpProbe", ("Port", Port)),
                    Action("CommandProbe", ("Command", Closed(("Values", Arguments())))),
                },
            }),
        ("InitialDelaySeconds", Number(minimum: 0, maximum: 300)),
        ("PeriodSeconds", Number(minimum: 1, maximum: 120)),
        ("TimeoutSeconds", Number(minimum: 1, maximum: 60)),
        ("FailureThreshold", Number(minimum: 1, maximum: 10)),
        ("SuccessThreshold", Number(minimum: 1, maximum: 10)));

    private static BsonDocument Action(string kind, params (string Name, BsonDocument Schema)[] properties) => Closed(
    [
        ("_t", new BsonDocument("enum", new BsonArray { new BsonArray { "ProbeAction", kind } })), .. properties,
    ]);

    private static BsonDocument Arguments() => new()
    {
        ["bsonType"] = "array",
        ["minItems"] = 1,
        ["maxItems"] = 64,
        ["items"] = new BsonDocument { ["bsonType"] = "string", ["maxLength"] = 1024 },
    };

    private static BsonDocument Closed(params (string Name, BsonDocument Schema)[] properties) => new()
    {
        ["bsonType"] = "object",
        ["additionalProperties"] = false,
        ["required"] = new BsonArray(properties.Select(property => property.Name)),
        ["properties"] = new BsonDocument(
            properties.Select(property => new BsonElement(property.Name, property.Schema))),
    };

    private static BsonDocument Nullable(BsonDocument schema) => new()
    {
        ["oneOf"] = new BsonArray { new BsonDocument("bsonType", "null"), schema },
    };

    private static BsonDocument Text(int maximumLength) =>
        new() { ["bsonType"] = "string", ["minLength"] = 1, ["maxLength"] = maximumLength };

    private static BsonDocument Number(int minimum, int maximum) =>
        new() { ["bsonType"] = "int", ["minimum"] = minimum, ["maximum"] = maximum };
}
