// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Pole.Features.Functions.Application;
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
        var address = new FunctionPublicAddress(
            Options.Create(new FunctionPublicAddressOptions { PublicUrl = publicUrl })).Of(App());

        Assert.Equal(expected, address);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("https://functions.example.com", "https://functions.example.com/functions/shop-jobs")]
    public void Feature_reads_the_address_from_the_configuration(string? publicUrl, string? expected)
    {
        using var host = BuildHost(publicUrl);

        Assert.Equal(expected, host.Services.GetRequiredService<FunctionPublicAddress>().Of(App()));
    }

    [Fact]
    public async Task Invalid_address_prevents_startup()
    {
        using var host = BuildHost("functions.example.com");

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Functions:PublicUrl", error.Message, StringComparison.Ordinal);
    }

    private static IHost BuildHost(string? publicUrl) => new HostBuilder()
        .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Functions:PublicUrl"] = publicUrl }))
        .ConfigureServices(services => services.AddFunctionAppsFeature())
        .Build();

    private static FunctionApp App() => FunctionAppFactory.CreatePrepared(
        "tenant",
        "group",
        new FunctionPlacementIdentity("deployment", "cell", "target"),
        "shop-jobs",
        "shop-jobs",
        DateTimeOffset.UtcNow,
        FunctionAppFactory.DefaultCreateOptions);

    private static ValidateOptionsResult Validate(string publicUrl) =>
        new FunctionPublicAddressOptionsValidator().Validate(
            null,
            new FunctionPublicAddressOptions { PublicUrl = publicUrl });
}
