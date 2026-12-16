// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Search;
using Pole.Features.ResourceGroups.Application.Search;
using Pole.Features.Search.Application.Common;
using Pole.Features.Search.Application.Mongo;
using Pole.Features.Search.Contracts;
using Pole.Features.Search.Domain;
using Pole.Features.WebServices.Application.Search;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Search;

/// <summary>
///     The rendered read-scope condition of search. Search documents store <c>ResourceGroupId</c> as an F# option, so
///     these facts pin how a selected group renders against the stored representation.
/// </summary>
public sealed class SearchReadScopeFilterTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string GroupA = "507f1f77bcf86cd799439021";
    private const string GroupB = "507f1f77bcf86cd799439022";

    private static readonly SearchSourceType Groups = ResourceGroupSearchProjection.SourceType;
    private static readonly SearchSourceType Web = WebServiceSearchProjection.SourceType;
    private static readonly SearchSourceType Redis = RedisServiceSearchProjection.SourceType;

    [Fact]
    public void All_groups_keep_every_document_of_the_type_including_ungrouped_ones()
    {
        var filter = Render(Scoped(Web, All()), Scoped(Redis, All()));

        Assert.Equal(TypeIn(Web, Redis), filter);
    }

    [Fact]
    public void Selected_groups_match_the_stored_option_value_of_the_group()
    {
        var filter = Render(Scoped(Web, Selected(GroupB, GroupA)));

        Assert.Equal(
            new BsonDocument
            {
                ["ResourceTypeId"] = new BsonDocument("$in", new BsonArray { Web.ResourceTypeId.Value }),
                ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray { Stored(GroupA), Stored(GroupB) }),
            },
            filter);
    }

    [Fact]
    public void Each_selection_gets_its_own_branch_and_types_with_the_same_selection_share_one()
    {
        var filter = Render(
            Scoped(Groups, Selected(GroupA)),
            Scoped(Web, All()),
            Scoped(Redis, Selected(GroupA)));

        Assert.Equal(
            new BsonDocument(
                "$or",
                new BsonArray
                {
                    new BsonDocument
                    {
                        ["ResourceTypeId"] = new BsonDocument(
                            "$in",
                            new BsonArray { Groups.ResourceTypeId.Value, Redis.ResourceTypeId.Value }),
                        ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray { Stored(GroupA) }),
                    },
                    TypeIn(Web),
                }),
            filter);
    }

    [Fact]
    public void An_empty_selection_hides_its_type()
    {
        var filter = Render(Scoped(Web, Selected()), Scoped(Redis, All()));

        Assert.Equal(TypeIn(Redis), filter);
    }

    [Fact]
    public void Nothing_visible_matches_nothing()
    {
        Assert.Equal(TypeIn(), Render(Scoped(Web, Selected()), Scoped(Redis, Selected())));
        Assert.Equal(TypeIn(), Render());
    }

    [Fact]
    public void The_source_match_combines_tenant_key_prefix_and_read_scope_in_one_match()
    {
        var query = new SearchQuery(
            "Orders",
            TenantId,
            1,
            10,
            ListModule.OfSeq([Scoped(Web, Selected(GroupA))]));

        var filter = RenderFilter(SearchProjectionFilters.sourceMatch(query));

        Assert.Equal(
            new BsonDocument
            {
                ["TenantId"] = TenantId,
                ["SearchKeys"] = new BsonDocument(
                    "$elemMatch",
                    new BsonDocument("Value", new BsonRegularExpression("^orders"))),
                ["ResourceTypeId"] = new BsonDocument("$in", new BsonArray { Web.ResourceTypeId.Value }),
                ["ResourceGroupId"] = new BsonDocument("$in", new BsonArray { Stored(GroupA) }),
            },
            filter);
    }

    /// <summary>How the driver stores <c>Some groupId</c>: the option's mapped <c>Value</c> member.</summary>
    internal static BsonDocument Stored(string groupId) => new("Value", groupId);

    [Fact]
    public void A_scope_of_another_tenant_is_rejected()
    {
        var otherTenant = TenantReadScope.AllGroups("507f1f77bcf86cd799439012");

        var error = Assert.Throws<ArgumentException>(() => Render(Scoped(Web, All()), Scoped(Redis, otherTenant)));
        Assert.Contains(Redis.ResourceTypeId.Value, error.Message);

        var query = new SearchQuery("orders", TenantId, 1, 10, ListModule.OfSeq([Scoped(Web, otherTenant)]));
        Assert.Throws<ArgumentException>(() => SearchProjectionFilters.sourceMatch(query));
    }

    [Fact]
    public void A_type_with_two_scopes_is_rejected()
    {
        var error = Assert.Throws<ArgumentException>(() => Render(Scoped(Web, Selected(GroupA)), Scoped(Web, All())));

        Assert.Contains(Web.ResourceTypeId.Value, error.Message);
    }

    private static TenantReadScope All() => TenantReadScope.AllGroups(TenantId);

    private static TenantReadScope Selected(params string[] groups) => TenantReadScope.SelectedGroups(TenantId, groups);

    private static SearchTypeScope Scoped(SearchSourceType type, TenantReadScope scope) => new(type, scope);

    private static BsonDocument TypeIn(params SearchSourceType[] types) => new(
        "ResourceTypeId",
        new BsonDocument("$in", new BsonArray(types.Select(type => type.ResourceTypeId.Value))));

    private static BsonDocument Render(params SearchTypeScope[] types) =>
        RenderFilter(SearchProjectionFilters.readScope(TenantId, ListModule.OfSeq(types)));

    private static BsonDocument RenderFilter(FilterDefinition<SearchSourceDocument> filter) => filter.Render(
        new RenderArgs<SearchSourceDocument>(
            BsonSerializer.LookupSerializer<SearchSourceDocument>(),
            BsonSerializer.SerializerRegistry));
}

/// <summary>
///     The read-scope condition against stored documents. A document without a group, such as a pending
///     operational-status document before its snapshot, stores <c>ResourceGroupId: null</c>: only all-groups access
///     matches it.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SearchReadScopeFilterMongoTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    [Fact]
    public async Task A_document_without_a_group_matches_only_all_groups()
    {
        var tenantId = ObjectId.GenerateNewId().ToString();
        var groupA = ObjectId.GenerateNewId().ToString();
        var groupB = ObjectId.GenerateNewId().ToString();
        var sources = Database.GetCollection<SearchSourceDocument>("SearchSourceDocuments");
        var inA = Document(tenantId, groupA);
        var inB = Document(tenantId, groupB);
        var ungrouped = Document(tenantId, null);
        await sources.InsertManyAsync([inA, inB, ungrouped]);

        var stored = await Database.GetCollection<BsonDocument>("SearchSourceDocuments")
            .Find(new BsonDocument("_id", new ObjectId(ungrouped.Id)))
            .SingleAsync();
        Assert.Equal(BsonNull.Value, stored["ResourceGroupId"]);
        Assert.Equal(
            new BsonDocument("Value", groupA),
            (await Database.GetCollection<BsonDocument>("SearchSourceDocuments")
                .Find(new BsonDocument("_id", new ObjectId(inA.Id)))
                .SingleAsync())["ResourceGroupId"]);

        Assert.Equal([inA.Id], await MatchingAsync(sources, TenantReadScope.SelectedGroups(tenantId, [groupA])));
        Assert.Equal(
            new[] { inA.Id, inB.Id }.Order(),
            await MatchingAsync(sources, TenantReadScope.SelectedGroups(tenantId, [groupA, groupB])));
        Assert.Empty(await MatchingAsync(sources, TenantReadScope.SelectedGroups(tenantId, [])));
        Assert.Equal(
            new[] { inA.Id, inB.Id, ungrouped.Id }.Order(),
            await MatchingAsync(sources, TenantReadScope.AllGroups(tenantId)));
    }

    private static async Task<IReadOnlyList<string>> MatchingAsync(
        IMongoCollection<SearchSourceDocument> sources,
        TenantReadScope scope)
    {
        var filter = Builders<SearchSourceDocument>.Filter.And(
            Builders<SearchSourceDocument>.Filter.Eq(source => source.TenantId, scope.TenantId),
            SearchProjectionFilters.readScope(
                scope.TenantId,
                ListModule.OfSeq([new SearchTypeScope(WebServiceSearchProjection.SourceType, scope)])));
        var matched = await sources.Find(filter).ToListAsync();
        return matched.Select(source => source.Id).Order().ToArray();
    }

    private static SearchSourceDocument Document(string tenantId, string? groupId) => new(
        ObjectId.GenerateNewId().ToString(),
        WebServiceSearchProjection.SourceType.ResourceTypeId.Value,
        WebServiceSearchProjection.SourceType.ApiName,
        WebServiceSearchProjection.SourceType.SortOrder,
        tenantId,
        ObjectId.GenerateNewId().ToString(),
        "",
        groupId is null ? FSharpOption<string>.None : FSharpOption<string>.Some(groupId),
        FSharpOption<string>.None,
        [],
        FSharpOption<SearchOperationalStatus>.None);
}
