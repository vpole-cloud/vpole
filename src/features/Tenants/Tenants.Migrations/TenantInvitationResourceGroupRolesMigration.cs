// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Tenants.Migrations;

/// <summary>
///     Lets an invitation offer roles in single resource groups, with or without a tenant-wide role. Existing
///     invitations offer none.
/// </summary>
public sealed class TenantInvitationResourceGroupRolesMigration : IMigration
{
    private const string CollectionName = "TenantInvitations";
    private const string Field = "ResourceGroupRoles";

    public ObjectId Id => new("6b276e00a213917a38c38003");
    public string Name => "Tenant invitation resource group roles";

    public string Description =>
        "Adds resource group roles to invitations and makes the tenant-wide role optional in the invitation schema.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        await context.GetCollection<BsonDocument>(CollectionName)
            .UpdateManyAsync(
                Builders<BsonDocument>.Filter.Exists(Field, false),
                Builders<BsonDocument>.Update.Set(Field, new BsonArray()),
                new UpdateOptions { BypassDocumentValidation = true },
                cancellationToken);

        // Extend the live validator, so this migration does not depend on how earlier ones build their schema.
        using var descriptions = await context.ListCollectionsAsync(
            new ListCollectionsOptions { Filter = new BsonDocument("name", CollectionName) },
            cancellationToken);
        var description = await descriptions.FirstAsync(cancellationToken);
        var validator = description["options"]["validator"].AsBsonDocument.DeepClone().AsBsonDocument;
        var schema = validator["$jsonSchema"].AsBsonDocument;
        var required = schema["required"].AsBsonArray;
        if (!required.Contains(Field))
            required.Add(Field);
        schema["properties"]["Role"] = new BsonDocument("enum", new BsonArray { 0, 1, 2, 3, BsonNull.Value });
        schema["properties"][Field] = new BsonDocument
        {
            ["bsonType"] = "array",
            ["items"] = new BsonDocument
            {
                ["bsonType"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new BsonArray { "ResourceGroupId", "Role" },
                ["properties"] = new BsonDocument
                {
                    ["ResourceGroupId"] = new BsonDocument("bsonType", "objectId"),
                    ["Role"] = new BsonDocument("enum", new BsonArray { 0, 1, 2 }),
                },
            },
        };
        await context.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["collMod"] = CollectionName,
                ["validator"] = validator,
                ["validationLevel"] = "strict",
                ["validationAction"] = "error",
            },
            cancellationToken: cancellationToken);
    }
}
