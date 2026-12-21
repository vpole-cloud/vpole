// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Domain;
using Pole.Features.Postgres.Domain;
using Pole.Features.Quotas.Domain;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Search.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Features.WebServices.Domain;
using Pole.Multitenancy.Primitives;
using Xunit;

namespace Pole.Tests.Integration.Database;

public sealed class TenantMongoFilterTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string GroupA = "507f1f77bcf86cd799439021";
    private const string GroupB = "507f1f77bcf86cd799439022";

    [Fact]
    public void Tenant_filter_uses_the_concrete_member_mapping()
    {
        Assert.Equal(new BsonDocument("TenantId", TenantId), Render<OrdinaryDocument>());
        Assert.Equal(new BsonDocument("owner", TenantId), Render<AliasedDocument>());
        Assert.Equal(new BsonDocument("owner", new ObjectId(TenantId)), Render<ObjectIdDocument>());
    }

    [Fact]
    public void Tenant_identity_documents_filter_by_their_actual_id_field()
    {
        Assert.Equal(new BsonDocument("_id", TenantId), Render<TenantQuotaPolicy>());
        Assert.Equal(new BsonDocument("_id", TenantId), Render<TenantQuotaUsage>());
    }

    [Fact]
    public void Fsharp_explicit_implementations_keep_the_concrete_property_representation()
    {
        Assert.Equal(new BsonDocument("TenantId", new ObjectId(TenantId)), Render<PostgresCluster>());
        Assert.Equal(new BsonDocument("TenantId", TenantId), Render<SearchDocument>());
        Assert.Equal(new BsonDocument("TenantId", TenantId), Render<SearchSourceDocument>());
        Assert.Equal(new BsonDocument("TenantId", TenantId), Render<SearchProjectionVersionDocument>());
    }

    [Fact]
    public void Resolved_context_filters_use_the_same_concrete_mapping()
    {
        var context = new TenantContext(TenantId, "tenant", TenantRole.Owner, ResourceGroupRoles.None);
        var filter = Builders<ObjectIdDocument>.Filter.ForTenant(context);
        Assert.Equal(Render<ObjectIdDocument>(), Render(filter));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Missing_tenant_ids_are_rejected(string? tenantId) =>
        Assert.ThrowsAny<ArgumentException>(() => Builders<OrdinaryDocument>.Filter.ForTenant(tenantId!));

    [Fact]
    public void Null_context_and_builder_are_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => Builders<OrdinaryDocument>.Filter.ForTenant((TenantContext)null!));
        Assert.Throws<ArgumentNullException>(() => MongoFilterExtensions.ForTenant<OrdinaryDocument>(null!, TenantId));
        Assert.Throws<ArgumentNullException>(() => MongoFilterExtensions.ForTenant<OrdinaryDocument>(
            null!,
            new TenantContext(TenantId, "tenant", TenantRole.Owner, ResourceGroupRoles.None)));
    }

    [Fact]
    public void All_groups_scope_keeps_only_the_tenant_condition()
    {
        var scope = TenantReadScope.AllGroups(TenantId);

        Assert.Equal(new BsonDocument("TenantId", TenantId), RenderScope<OrdinaryGroupDocument>(scope));
        Assert.Equal(new BsonDocument("owner", new ObjectId(TenantId)), RenderScope<ObjectIdGroupDocument>(scope));
    }

    [Fact]
    public void Selected_groups_use_the_concrete_group_mapping()
    {
        var scope = TenantReadScope.SelectedGroups(TenantId, [GroupA]);

        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray { GroupA }),
            },
            RenderScope<OrdinaryGroupDocument>(scope));
        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["group"] = new BsonDocument("$in", new BsonArray { GroupA }),
            },
            RenderScope<AliasedGroupDocument>(scope));
        Assert.Equal(
            new BsonDocument
            {
                ["owner"] = new ObjectId(TenantId),
                ["group"] = new BsonDocument("$in", new BsonArray { new ObjectId(GroupA) }),
            },
            RenderScope<ObjectIdGroupDocument>(scope));
    }

    [Fact]
    public void An_empty_selection_keeps_the_group_condition_and_matches_nothing()
    {
        var scope = TenantReadScope.SelectedGroups(TenantId, []);

        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray()),
            },
            RenderScope<OrdinaryGroupDocument>(scope));
        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = new ObjectId(TenantId),
                ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray()),
            },
            RenderScope<PostgresCluster>(scope));
    }

    [Fact]
    public void Narrowing_to_a_group_outside_the_scope_renders_an_empty_selection()
    {
        var scope = TenantReadScope.SelectedGroups(TenantId, [GroupA]).Narrow(GroupB);

        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray()),
            },
            RenderScope<WebService>(scope));
    }

    [Fact]
    public void Group_owned_domain_documents_keep_their_configured_group_representation()
    {
        var scope = TenantReadScope.SelectedGroups(TenantId, [GroupA]);
        var stringGroup = new BsonDocument("$in", new BsonArray { GroupA });
        var objectIdGroup = new BsonDocument("$in", new BsonArray { new ObjectId(GroupA) });

        Assert.Equal(stringGroup, RenderScope<WebService>(scope)["ResourceGroupId"]);
        Assert.Equal(stringGroup, RenderScope<Redis>(scope)["ResourceGroupId"]);
        Assert.Equal(stringGroup, RenderScope<FunctionApp>(scope)["ResourceGroupId"]);
        Assert.Equal(stringGroup, RenderScope<Secret>(scope)["ResourceGroupId"]);
        Assert.Equal(stringGroup, RenderScope<SecretProjection>(scope)["ResourceGroupId"]);
        Assert.Equal(stringGroup, RenderScope<BackupDestination>(scope)["ResourceGroupId"]);
        Assert.Equal(objectIdGroup, RenderScope<ResourceDeployment>(scope)["ResourceGroupId"]);
        Assert.Equal(objectIdGroup, RenderScope<ResourceRegistration>(scope)["ResourceGroupId"]);
        Assert.Equal(objectIdGroup, RenderScope<IsolationScope>(scope)["ResourceGroupId"]);
        Assert.Equal(objectIdGroup, RenderScope<RuntimeCell>(scope)["ResourceGroupId"]);
    }

    [Fact]
    public void Fsharp_explicit_group_implementation_keeps_the_concrete_property_representation() => Assert.Equal(
        new BsonDocument
        {
            ["TenantId"] = new ObjectId(TenantId),
            ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray { new ObjectId(GroupA) }),
        },
        RenderScope<PostgresCluster>(TenantReadScope.SelectedGroups(TenantId, [GroupA])));

    [Fact]
    public void A_group_identified_by_its_own_id_uses_the_shared_scope_helper()
    {
        var filter = Builders<ResourceGroup>.Filter.InReadScope(
            group => group.Id,
            TenantReadScope.SelectedGroups(TenantId, [GroupA]));

        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = new ObjectId(TenantId),
                ["_id"] = new BsonDocument("$in", new BsonArray { new ObjectId(GroupA) }),
            },
            Render(filter));
    }

    [Fact]
    public void Read_scope_filters_reject_missing_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => Builders<OrdinaryGroupDocument>.Filter.ForReadScope(null!));
        Assert.Throws<ArgumentNullException>(() => MongoFilterExtensions.ForReadScope<OrdinaryGroupDocument>(
            null!,
            TenantReadScope.AllGroups(TenantId)));
        Assert.Throws<ArgumentNullException>(() => Builders<OrdinaryGroupDocument>.Filter.InReadScope(
            null!,
            TenantReadScope.AllGroups(TenantId)));
    }

    [Fact]
    public void A_document_of_two_groups_needs_every_group_field_in_the_scope()
    {
        FilterDefinition<TwoGroupDocument> Filter(TenantReadScope scope) =>
            Builders<TwoGroupDocument>.Filter.InReadScope(
                scope,
                document => document.SourceResourceGroupId,
                document => document.DestinationResourceGroupId);

        Assert.Equal(new BsonDocument("TenantId", TenantId), Render(Filter(TenantReadScope.AllGroups(TenantId))));
        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["source"] = new BsonDocument("$in", new BsonArray()),
                ["DestinationResourceGroupId"] = new BsonDocument("$in", new BsonArray()),
            },
            Render(Filter(TenantReadScope.SelectedGroups(TenantId, []))));
        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["source"] = new BsonDocument("$in", new BsonArray { GroupA, GroupB }),
                ["DestinationResourceGroupId"] = new BsonDocument("$in", new BsonArray { GroupA, GroupB }),
            },
            Render(Filter(TenantReadScope.SelectedGroups(TenantId, [GroupA, GroupB]))));
    }

    [Fact]
    public void A_single_group_field_and_its_own_overload_render_the_same_decision()
    {
        var scope = TenantReadScope.SelectedGroups(TenantId, [GroupA]);

        Assert.Equal(
            RenderScope<OrdinaryGroupDocument>(scope),
            Render(Builders<OrdinaryGroupDocument>.Filter.InReadScope(scope, document => document.ResourceGroupId)));
    }

    [Fact]
    public void A_read_scope_without_a_group_field_is_rejected()
    {
        var scope = TenantReadScope.AllGroups(TenantId);

        Assert.Throws<ArgumentException>(() => Builders<TwoGroupDocument>.Filter.InReadScope(scope));
        Assert.Throws<ArgumentException>(() =>
            Builders<TwoGroupDocument>.Filter.InReadScope(scope, document => document.SourceResourceGroupId, null!));
    }

    private static BsonDocument Render<TDocument>()
        where TDocument : ITenantOwned => Render(Builders<TDocument>.Filter.ForTenant(TenantId));

    private static BsonDocument RenderScope<TDocument>(TenantReadScope scope)
        where TDocument : IResourceGroupOwned => Render(Builders<TDocument>.Filter.ForReadScope(scope));

    private static BsonDocument Render<TDocument>(FilterDefinition<TDocument> filter)
    {
        var registry = BsonSerializer.SerializerRegistry;
        return filter.Render(new RenderArgs<TDocument>(registry.GetSerializer<TDocument>(), registry));
    }

    private sealed record OrdinaryDocument(
        string TenantId
    ) : ITenantOwned;

    private sealed record AliasedDocument(
        [property: BsonElement("owner")] string TenantId
    ) : ITenantOwned;

    private sealed record ObjectIdDocument(
        [property: BsonElement("owner")]
        [property: BsonRepresentation(BsonType.ObjectId)]
        string TenantId
    ) : ITenantOwned;

    private sealed record TwoGroupDocument(
        string TenantId,
        [property: BsonElement("source")] string SourceResourceGroupId,
        string DestinationResourceGroupId
    ) : ITenantOwned;

    private sealed record OrdinaryGroupDocument(
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    private sealed record AliasedGroupDocument(
        string TenantId,
        [property: BsonElement("group")] string ResourceGroupId
    ) : IResourceGroupOwned;

    private sealed record ObjectIdGroupDocument(
        [property: BsonElement("owner")]
        [property: BsonRepresentation(BsonType.ObjectId)]
        string TenantId,
        [property: BsonElement("group")]
        [property: BsonRepresentation(BsonType.ObjectId)]
        string ResourceGroupId
    ) : IResourceGroupOwned;
}
