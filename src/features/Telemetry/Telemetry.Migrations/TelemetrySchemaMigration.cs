// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Telemetry.Migrations;

public sealed class TelemetrySchemaMigration : IMigration
{
    private const string Collection = "TelemetryDestinations";

    public ObjectId Id => new("6aee6a00b291b17648c002fa");
    public string Name => "Telemetry destination schema and tenant-name uniqueness";
    public string Description => "Requires tenant, group and scope ownership and settings of a known destination kind.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        await context.CreateCollectionAsync(
            Collection,
            new CreateCollectionOptions<BsonDocument>
            {
                Validator = new BsonDocument("$jsonSchema", Destination()),
                ValidationLevel = DocumentValidationLevel.Strict,
                ValidationAction = DocumentValidationAction.Error,
            },
            cancellationToken);
        await context.GetCollection<BsonDocument>(Collection)
            .Indexes
            .CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    Builders<BsonDocument>.IndexKeys.Ascending("TenantId").Ascending("Name"),
                    new CreateIndexOptions { Name = "UX_TelemetryDestinations_Tenant_Name", Unique = true }),
                cancellationToken: cancellationToken);
    }

    // Frozen BSON definitions. Changes to Domain serializers require a new migration.
    private static BsonDocument Destination() => Object(
        ("_id", Type("objectId")),
        ("TenantId", Type("objectId")),
        ("ResourceGroupId", Type("objectId")),
        ("IsolationScopeId", Type("objectId")),
        ("Name", Text(63)),
        ("Settings", External()),
        ("Revision", new BsonDocument { ["bsonType"] = "long", ["minimum"] = 1L }),
        ("ReferenceFence", new BsonDocument { ["bsonType"] = "long", ["minimum"] = 0L }),
        ("Timestamps", Object(("CreatedAtUtc", Type("date")), ("UpdatedAtUtc", Type("date")))));

    private static BsonDocument External() => Variant(
        "TelemetryDestinationSettings",
        "ExternalTelemetrySettings",
        ("Endpoint", Text(2048)),
        ("Protocol", new BsonDocument("enum", new BsonArray { "Grpc", "HttpProtobuf" })),
        ("Headers", new BsonDocument
        {
            ["bsonType"] = "array",
            ["maxItems"] = 16,
            ["items"] = Object(("Name", Text(128)), ("Value", SecretKey())),
        }),
        ("Tls", new BsonDocument(
            "oneOf",
            new BsonArray
            {
                Variant("TelemetryTls", "SystemTrustTls"),
                Variant("TelemetryTls", "CustomCaTls", ("Certificate", SecretKey())),
                Variant("TelemetryTls", "InsecureTls"),
            })));

    private static BsonDocument SecretKey() => Object(("SecretId", Type("objectId")), ("Key", Text(128)));

    private static BsonDocument Variant(
        string root,
        string leaf,
        params (string Name, BsonDocument Schema)[] fields) => Object(
        [("_t", new BsonDocument("enum", new BsonArray { new BsonArray { root, leaf } })), .. fields]);

    private static BsonDocument Object(params (string Name, BsonDocument Schema)[] fields) => new()
    {
        ["bsonType"] = "object",
        ["additionalProperties"] = false,
        ["required"] = new BsonArray(fields.Select(field => field.Name)),
        ["properties"] = new BsonDocument(fields.Select(field => new BsonElement(field.Name, field.Schema))),
    };

    private static BsonDocument Type(string type) => new("bsonType", type);

    private static BsonDocument Text(int maximum) =>
        new() { ["bsonType"] = "string", ["minLength"] = 1, ["maxLength"] = maximum };
}
