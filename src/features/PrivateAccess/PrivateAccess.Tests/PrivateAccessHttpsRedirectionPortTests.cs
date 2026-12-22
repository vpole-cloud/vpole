// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Pole.Features.PrivateAccess.Runtime;
using Xunit;

namespace Pole.Features.PrivateAccess.Tests;

public sealed class PrivateAccessHttpsRedirectionPortTests
{
    [Fact]
    public void Disabled_NeedsNoPort() =>
        PrivateAccessRuntime.RequireHttpsRedirectionPort(Configuration(("PrivateAccess:Enabled", "false")));

    [Theory]
    [InlineData("https_port")]
    [InlineData("HTTPS_PORT")]
    [InlineData("ANCM_HTTPS_PORT")]
    public void Enabled_AcceptsTheKeysHttpsRedirectionReads(string key) =>
        PrivateAccessRuntime.RequireHttpsRedirectionPort(
            Configuration(("PrivateAccess:Enabled", "true"), (key, "443")));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("-443")]
    public void Enabled_WithoutAUsablePort_StopsStartup(string? port)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            PrivateAccessRuntime.RequireHttpsRedirectionPort(
                Configuration(("PrivateAccess:Enabled", "true"), ("https_port", port))));

        Assert.Contains("https_port", exception.Message, StringComparison.Ordinal);
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(value => new KeyValuePair<string, string?>(value.Key, value.Value)))
            .Build();
}
