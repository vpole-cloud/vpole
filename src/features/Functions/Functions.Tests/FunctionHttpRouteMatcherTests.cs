// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Gateway;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionHttpRouteMatcherTests
{
    private static readonly ImmutableList<FunctionHttpRouteBinding> Routes =
    [
        new(
            "literal-trigger",
            "literal",
            "orders/special",
            ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "GET"),
            FunctionExposure.Public),
        new(
            "parameter-trigger",
            "by-id",
            "orders/{id}",
            ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "GET", "POST"),
            FunctionExposure.Public),
        new(
            "internal-trigger",
            "internal",
            "orders/{id}",
            ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "GET"),
            FunctionExposure.Internal),
    ];

    [Theory]
    [InlineData("orders/special", "GET", FunctionExposure.Public, "literal")]
    [InlineData("orders/42", "post", FunctionExposure.Public, "by-id")]
    [InlineData("/orders/42/", "GET", FunctionExposure.Internal, "internal")]
    public void Match_respects_literals_parameters_methods_and_exposure(
        string path,
        string method,
        FunctionExposure exposure,
        string expectedHandler)
    {
        var match = FunctionHttpRouteMatcher.Match(Routes, path, method, exposure);

        Assert.Equal(expectedHandler, Assert.IsType<FunctionHttpRouteBinding>(match.Value).HandlerName);
    }

    [Theory]
    [InlineData("orders", "GET", FunctionExposure.Public)]
    [InlineData("orders/42/extra", "GET", FunctionExposure.Public)]
    [InlineData("orders/..", "GET", FunctionExposure.Public)]
    [InlineData("orders/%2Fadmin", "GET", FunctionExposure.Public)]
    [InlineData("orders/%5Cadmin", "GET", FunctionExposure.Public)]
    public void Match_rejects_non_matching_routes(
        string path,
        string method,
        FunctionExposure exposure) => Assert.IsType<FunctionHttpRouteNotFound>(
        FunctionHttpRouteMatcher.Match(Routes, path, method, exposure).Value);

    [Theory]
    [InlineData("orders/42", "DELETE", FunctionExposure.Public, "GET,POST")]
    [InlineData("orders/special", "DELETE", FunctionExposure.Public, "GET,POST")]
    [InlineData("orders/42", "POST", FunctionExposure.Internal, "GET")]
    public void Match_with_another_method_lists_the_methods_of_every_route_on_the_path(
        string path,
        string method,
        FunctionExposure exposure,
        string expectedMethods)
    {
        var match = FunctionHttpRouteMatcher.Match(Routes, path, method, exposure);

        Assert.Equal(
            expectedMethods.Split(','),
            Assert.IsType<FunctionHttpMethodNotAllowed>(match.Value).AllowedMethods);
    }

    [Fact]
    public void Method_of_a_less_specific_route_on_the_path_is_still_served()
    {
        var match = FunctionHttpRouteMatcher.Match(Routes, "orders/special", "POST", FunctionExposure.Public);

        Assert.Equal("by-id", Assert.IsType<FunctionHttpRouteBinding>(match.Value).HandlerName);
    }

    [Fact]
    public void Earlier_literal_segment_wins_when_parameter_counts_are_equal()
    {
        var routes = new[]
        {
            new FunctionHttpRouteBinding(
                "parameter-first",
                "ParameterFirst",
                "{category}/details",
                ImmutableHashSet.Create("GET"),
                FunctionExposure.Public),
            new FunctionHttpRouteBinding(
                "literal-first",
                "LiteralFirst",
                "orders/{id}",
                ImmutableHashSet.Create("GET"),
                FunctionExposure.Public),
        };

        var match = FunctionHttpRouteMatcher.Match(routes, "orders/details", "GET", FunctionExposure.Public);

        Assert.Equal("LiteralFirst", Assert.IsType<FunctionHttpRouteBinding>(match.Value).HandlerName);
    }
}
