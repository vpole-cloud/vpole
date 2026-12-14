// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Migrations;

namespace Pole.Features.Tenants.Migrations;

/// <summary>
///     Adds the invitation issuer kind: a member, or the platform Owner recovery operation. Existing invitations
///     were issued by members.
/// </summary>
public sealed class TenantInvitationIssuerKindMigration : IMigration
{
    private const string CollectionName = "TenantInvitations";
    private const string Field = "IssuerKind";

    public ObjectId Id => new("6b1f3e80a213917a38c38002");
    public string Name => "Tenant invitation issuer kind";

    public string Description =>
        "Marks existing invitations as member-issued and requires the issuer kind in the invitation schema.";

    public async Task Up(IMongoDatabase context, CancellationToken cancellationToken = default)
    {
        await context.GetCollection<BsonDocument>(CollectionName)
            .UpdateManyAsync(
                Builders<BsonDocument>.Filter.Exists(Field, false),
                Builders<BsonDocument>.Update.Set(Field, 0),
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
        schema["properties"][Field] = new BsonDocument("enum", new BsonArray { 0, 1 });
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
