// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Telemetry.Migrations;

public sealed class TelemetryBindingDeclarationNameMigration : IMigration
{
    private const string Bindings = "TelemetryBindings";
    private const string DeclarationName = "DeclarationName";

    public ObjectId Id => new("6aeea000b291b17648c002fc");
    public string Name => "Telemetry binding declaration names";
    public string Description => "Adds the manifest name of a binding, unique within the tenant.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        using var collections = await context.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", Bindings) },
            cancellationToken);
        var validator = (await collections.FirstAsync(cancellationToken))["options"]["validator"].AsBsonDocument;
        var schema = validator["$jsonSchema"].AsBsonDocument;
        schema["properties"][DeclarationName] = new BsonDocument
        {
            ["bsonType"] = new BsonArray { "string", "null" },
            ["minLength"] = 1,
            ["maxLength"] = 63,
        };
        if (!schema["required"].AsBsonArray.Contains(DeclarationName))
            schema["required"].AsBsonArray.Add(DeclarationName);
        await context.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["collMod"] = Bindings,
                ["validator"] = validator,
                ["validationLevel"] = "strict",
                ["validationAction"] = "error",
            },
            cancellationToken: cancellationToken);

        var bindings = context.GetCollection<BsonDocument>(Bindings);
        await bindings.UpdateManyAsync(
            Builders<BsonDocument>.Filter.Exists(DeclarationName, false),
            Builders<BsonDocument>.Update.Set(DeclarationName, BsonNull.Value),
            cancellationToken: cancellationToken);
        await bindings.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId").Ascending(DeclarationName),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "UX_TelemetryBindings_Tenant_DeclarationName",
                    Unique = true,
                    PartialFilterExpression = Builders<BsonDocument>.Filter.Type(DeclarationName, BsonType.String),
                }),
            cancellationToken: cancellationToken);
    }
}
