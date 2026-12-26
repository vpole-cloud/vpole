// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Tests.Integration.Security;

public sealed class TrustedProxyTests
{
    private const string Ingress = "10.42.0.7";
    private const string Client = "203.0.113.9";

    [Fact]
    public async Task A_trusted_proxy_names_the_client()
    {
        await using var app = await StartAsync(Ingress);

        Assert.Equal(Client, await ClientAddressAsync(app, Ingress, Client));
    }

    [Fact]
    public async Task A_trusted_network_names_the_client_through_several_trusted_hops()
    {
        await using var app = await StartAsync("10.42.0.0/16");

        // The client, an outer proxy and the ingress; both proxies are inside the trusted network.
        Assert.Equal(Client, await ClientAddressAsync(app, Ingress, $"{Client}, 10.42.3.1"));
    }

    [Fact]
    public async Task A_forged_address_before_an_untrusted_hop_is_ignored()
    {
        await using var app = await StartAsync(Ingress);

        // 198.51.100.4 reached the ingress and claimed to forward 192.0.2.1; it is not trusted.
        Assert.Equal("198.51.100.4", await ClientAddressAsync(app, Ingress, "192.0.2.1, 198.51.100.4"));
    }

    [Fact]
    public async Task A_sender_that_is_not_a_trusted_proxy_cannot_choose_its_address()
    {
        await using var app = await StartAsync(Ingress);

        Assert.Equal("198.51.100.4", await ClientAddressAsync(app, "198.51.100.4", Client));
    }

    [Fact]
    public async Task Without_trusted_proxies_forwarded_headers_are_ignored()
    {
        await using var app = await StartAsync();

        Assert.Equal(Ingress, await ClientAddressAsync(app, Ingress, Client));
        Assert.Equal("127.0.0.1", await ClientAddressAsync(app, "127.0.0.1", Client));
    }

    [Fact]
    public async Task A_trusted_proxy_names_the_scheme_the_client_used()
    {
        await using var app = await StartAsync(Ingress);

        Assert.Equal("https", await SchemeAsync(app, Ingress, "https"));
    }

    // Traefik forwards a WebSocket upgrade received over TLS as wss; it is still an HTTPS request.
    [Theory]
    [InlineData("wss", "https")]
    [InlineData("WSS", "https")]
    [InlineData("ws", "http")]
    public async Task A_forwarded_websocket_scheme_is_the_matching_http_scheme(string forwarded, string expected)
    {
        await using var app = await StartAsync(Ingress);

        Assert.Equal(expected, await SchemeAsync(app, Ingress, forwarded));
    }

    [Theory]
    [InlineData("https")]
    [InlineData("wss")]
    public async Task A_sender_that_is_not_a_trusted_proxy_cannot_choose_the_scheme(string forwarded)
    {
        await using var app = await StartAsync(Ingress);

        Assert.Equal("http", await SchemeAsync(app, "198.51.100.4", forwarded));
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.42.0.0/99")]
    public async Task An_invalid_entry_prevents_startup(string entry)
    {
        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => StartAsync(entry));

        Assert.Contains(entry, exception.Message, StringComparison.Ordinal);
    }

    private static async Task<WebApplication> StartAsync(params string[] trustedProxies)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
            trustedProxies.Select((entry, index) =>
                new KeyValuePair<string, string?>($"Network:TrustedProxies:{index}", entry)));
        builder.Services.AddTrustedProxies(builder.Configuration);
        var app = builder.Build();
        try
        {
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["X-Test-Peer"]!);
                return next(context);
            });
            app.UseTrustedProxies();
            app.MapGet("/address", (HttpContext context) => context.Connection.RemoteIpAddress!.ToString());
            app.MapGet("/scheme", (HttpContext context) => context.Request.Scheme);
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    private static Task<string> ClientAddressAsync(
        WebApplication app,
        string peer,
        string forwardedFor) => GetAsync(app, "/address", peer, ("X-Forwarded-For", forwardedFor));

    // The test server's own scheme is http; the proxy forwards the client's.
    private static Task<string> SchemeAsync(
        WebApplication app,
        string peer,
        string forwardedProto) => GetAsync(
        app,
        "/scheme",
        peer,
        ("X-Forwarded-For", Client),
        ("X-Forwarded-Proto", forwardedProto));

    private static async Task<string> GetAsync(
        WebApplication app,
        string path,
        string peer,
        params (string Name, string Value)[] headers)
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Test-Peer", peer);
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }
}
