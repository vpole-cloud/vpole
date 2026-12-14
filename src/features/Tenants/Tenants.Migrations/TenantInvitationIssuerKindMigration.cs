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
        await TenantInvitationIndexesMigration.ApplySchemaAsync(
            context,
            CollectionName,
            InvitationSchema(),
            cancellationToken);
    }

    internal static BsonDocument InvitationSchema()
    {
        var schema = TenantInvitationIndexesMigration.InvitationSchema();
        schema["required"].AsBsonArray.Add(Field);
        schema["properties"].AsBsonDocument.Add(Field, new BsonDocument("enum", new BsonArray { 0, 1 }));
        return schema;
    }
}
