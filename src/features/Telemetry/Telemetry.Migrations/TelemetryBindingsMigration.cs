// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Telemetry.Migrations;

public sealed class TelemetryBindingsMigration : IMigration
{
    private const string Destinations = "TelemetryDestinations";
    private const string Bindings = "TelemetryBindings";
    private const string GroupDefaults = "TelemetryGroupDefaults";

    public ObjectId Id => new("6aee9a00b291b17648c002fb");
    public string Name => "Telemetry bindings and group defaults";

    public string Description =>
        "One binding per resource, one default per group, and lookups by destination and Secret group.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        await CreateAsync(context, Bindings, Binding(), cancellationToken);
        await CreateAsync(context, GroupDefaults, GroupDefault(), cancellationToken);
        var keys = Builders<BsonDocument>.IndexKeys;
        await context.GetCollection<BsonDocument>(Bindings)
            .Indexes
            .CreateManyAsync(
                [
                    new CreateIndexModel<BsonDocument>(
                        keys.Ascending("TenantId").Ascending("ResourceType").Ascending("ResourceId"),
                        new CreateIndexOptions { Name = "UX_TelemetryBindings_Tenant_Resource", Unique = true }),
                    new CreateIndexModel<BsonDocument>(
                        keys.Ascending("TenantId").Ascending("Delivery.DestinationId"),
                        new CreateIndexOptions { Name = "IX_TelemetryBindings_Tenant_Destination" }),
                ],
                cancellationToken);
        await context.GetCollection<BsonDocument>(GroupDefaults)
            .Indexes
            .CreateManyAsync(
                [
                    new CreateIndexModel<BsonDocument>(
                        keys.Ascending("TenantId").Ascending("ResourceGroupId"),
                        new CreateIndexOptions { Name = "UX_TelemetryGroupDefaults_Tenant_Group", Unique = true }),
                    new CreateIndexModel<BsonDocument>(
                        keys.Ascending("TenantId").Ascending("Delivery.DestinationId"),
                        new CreateIndexOptions { Name = "IX_TelemetryGroupDefaults_Tenant_Destination" }),
                ],
                cancellationToken);
        await context.GetCollection<BsonDocument>(Destinations)
            .Indexes
            .CreateOneAsync(
                new CreateIndexModel<BsonDocument>(
                    keys.Ascending("TenantId").Ascending("ResourceGroupId").Ascending("IsolationScopeId"),
                    new CreateIndexOptions { Name = "IX_TelemetryDestinations_Tenant_Group_Scope" }),
                cancellationToken: cancellationToken);
    }

    private static Task CreateAsync(
        IMongoDatabase context,
        string collection,
        BsonDocument schema,
        CancellationToken cancellationToken) => context.CreateCollectionAsync(
        collection,
        new CreateCollectionOptions<BsonDocument>
        {
            Validator = new BsonDocument("$jsonSchema", schema),
            ValidationLevel = DocumentValidationLevel.Strict,
            ValidationAction = DocumentValidationAction.Error,
        },
        cancellationToken);

    // Frozen BSON definitions. Changes to Domain serializers require a new migration.
    private static BsonDocument Binding() => Object(
        ("_id", Type("objectId")),
        ("TenantId", Type("objectId")),
        ("ResourceGroupId", Type("objectId")),
        ("ResourceType", Text()),
        ("ResourceId", Text()),
        ("Delivery", new BsonDocument("oneOf", new BsonArray { Destination(), Variant("OptedOutDelivery") })),
        ("Revision", Revision()),
        ("Timestamps", Timestamps()));

    private static BsonDocument GroupDefault() => Object(
        ("_id", Type("objectId")),
        ("TenantId", Type("objectId")),
        ("ResourceGroupId", Type("objectId")),
        ("Delivery", Destination()),
        ("Revision", Revision()),
        ("Timestamps", Timestamps()));

    private static BsonDocument Destination() => Variant(
        "DestinationDelivery",
        ("DestinationId", Type("objectId")),
        ("Signals", Object(("Logs", Type("bool")), ("Metrics", Type("bool")), ("Traces", Type("bool")))));

    private static BsonDocument Variant(string leaf, params (string Name, BsonDocument Schema)[] fields) => Object(
        [("_t", new BsonDocument("enum", new BsonArray { new BsonArray { "TelemetryDelivery", leaf } })), .. fields]);

    private static BsonDocument Revision() => new() { ["bsonType"] = "long", ["minimum"] = 1L };

    private static BsonDocument Timestamps() => Object(("CreatedAtUtc", Type("date")), ("UpdatedAtUtc", Type("date")));

    private static BsonDocument Object(params (string Name, BsonDocument Schema)[] fields) => new()
    {
        ["bsonType"] = "object",
        ["additionalProperties"] = false,
        ["required"] = new BsonArray(fields.Select(field => field.Name)),
        ["properties"] = new BsonDocument(fields.Select(field => new BsonElement(field.Name, field.Schema))),
    };

    private static BsonDocument Type(string type) => new("bsonType", type);

    private static BsonDocument Text() => new() { ["bsonType"] = "string", ["minLength"] = 1 };
}
