// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Collections;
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

    private static TenantReadScope All() => TenantReadScope.AllGroups(TenantId);

    private static TenantReadScope Selected(params string[] groups) => TenantReadScope.SelectedGroups(TenantId, groups);

    private static SearchTypeScope Scoped(SearchSourceType type, TenantReadScope scope) => new(type, scope);

    private static BsonDocument TypeIn(params SearchSourceType[] types) => new(
        "ResourceTypeId",
        new BsonDocument("$in", new BsonArray(types.Select(type => type.ResourceTypeId.Value))));

    private static BsonDocument Render(params SearchTypeScope[] types) =>
        RenderFilter(SearchProjectionFilters.readScope(ListModule.OfSeq(types)));

    private static BsonDocument RenderFilter(FilterDefinition<SearchSourceDocument> filter) => filter.Render(
        new RenderArgs<SearchSourceDocument>(
            BsonSerializer.LookupSerializer<SearchSourceDocument>(),
            BsonSerializer.SerializerRegistry));
}
