// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionPublicAddressTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("https://functions.example.com")]
    [InlineData("http://localhost:8081/")]
    [InlineData("https://example.com/gateway/")]
    public void Validator_accepts_an_empty_setting_and_web_addresses(string publicUrl) =>
        Assert.True(Validate(publicUrl).Succeeded);

    [Theory]
    [InlineData("functions.example.com")]
    [InlineData("/functions")]
    [InlineData("ftp://functions.example.com")]
    [InlineData("https://user:password@functions.example.com")]
    [InlineData("https://functions.example.com?a=b")]
    [InlineData("https://functions.example.com#top")]
    public void Validator_rejects_other_values_without_repeating_them(string publicUrl)
    {
        var result = Validate(publicUrl);

        Assert.True(result.Failed);
        Assert.DoesNotContain(publicUrl, result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("https://functions.example.com", "https://functions.example.com/functions/shop-jobs")]
    [InlineData("https://functions.example.com/", "https://functions.example.com/functions/shop-jobs")]
    [InlineData("https://example.com/gateway/", "https://example.com/gateway/functions/shop-jobs")]
    public void Address_joins_the_setting_and_the_route_of_the_app(string publicUrl, string? expected)
    {
        var app = FunctionAppFactory.CreatePrepared(
            "tenant",
            "group",
            new FunctionPlacementIdentity("deployment", "cell", "target"),
            "shop-jobs",
            "shop-jobs",
            DateTimeOffset.UtcNow,
            FunctionAppFactory.DefaultCreateOptions);

        var address = new FunctionPublicAddress(
            Options.Create(new FunctionPublicAddressOptions { PublicUrl = publicUrl })).Of(app);

        Assert.Equal(expected, address);
    }

    private static ValidateOptionsResult Validate(string publicUrl) =>
        new FunctionPublicAddressOptionsValidator().Validate(
            null,
            new FunctionPublicAddressOptions { PublicUrl = publicUrl });
}
