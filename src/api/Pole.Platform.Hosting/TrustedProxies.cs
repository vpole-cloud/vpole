// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = System.Net.IPNetwork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Pole.Platform.Hosting;

/// <summary>
///     The proxies, such as the cluster ingress, whose <c>X-Forwarded-For</c> header names the client. An entry is an
///     IP address or a CIDR network. Without entries the connection's address is the client and forwarded headers
///     are ignored, so no caller can choose its recorded address.
/// </summary>
public sealed class TrustedProxySettings
{
    public const string SectionName = "Network";

    public string[] TrustedProxies { get; set; } = [];

    internal static bool TryParse(
        string entry,
        out IPAddress? address,
        out IPNetwork? network)
    {
        address = null;
        network = null;
        var value = entry.Trim();
        if (value.Contains('/'))
        {
            if (!IPNetwork.TryParse(value, out var parsed))
                return false;
            network = parsed;
            return true;
        }

        return IPAddress.TryParse(value, out address);
    }
}

internal sealed class TrustedProxySettingsValidator : IValidateOptions<TrustedProxySettings>
{
    public ValidateOptionsResult Validate(string? name, TrustedProxySettings options)
    {
        var invalid = options.TrustedProxies
            .Where(entry => !TrustedProxySettings.TryParse(entry, out _, out _))
            .ToArray();
        return invalid.Length == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{TrustedProxySettings.SectionName}:TrustedProxies must contain IP addresses or CIDR networks; " +
                $"invalid: {string.Join(", ", invalid)}.");
    }
}

public static class TrustedProxies
{
    /// <summary>Binds <see cref="TrustedProxySettings" /> and configures forwarded headers from them.</summary>
    public static IServiceCollection AddTrustedProxies(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TrustedProxySettings>, TrustedProxySettingsValidator>());
        services.AddOptions<TrustedProxySettings>()
            .Bind(configuration.GetSection(TrustedProxySettings.SectionName))
            .ValidateOnStart();
        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<TrustedProxySettings>>((options, settings) =>
            {
                // The scheme matters behind a TLS-terminating proxy: HTTPS redirection and the Private Access
                // stream endpoint check Request.IsHttps. Both headers follow the same trusted-hop walk.
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                // The defaults trust loopback; only configured proxies are trusted. Processing stops at the first
                // address that is not a trusted proxy, so the chain may be longer than one hop.
                options.KnownProxies.Clear();
                options.KnownIPNetworks.Clear();
                options.ForwardLimit = null;
                foreach (var entry in settings.Value.TrustedProxies)
                {
                    TrustedProxySettings.TryParse(entry, out var address, out var network);
                    if (address is not null)
                        options.KnownProxies.Add(address);
                    if (network is not null)
                        options.KnownIPNetworks.Add(network.Value);
                }
            });
        return services;
    }

    /// <summary>
    ///     Replaces the connection's remote address with the client named by trusted proxies. Without trusted
    ///     proxies the middleware is not added: with empty lists it would trust every sender.
    /// </summary>
    public static WebApplication UseTrustedProxies(this WebApplication app)
    {
        if (app.Services.GetRequiredService<IOptions<TrustedProxySettings>>().Value.TrustedProxies.Length > 0)
        {
            app.UseForwardedHeaders();
            app.Use((context, next) =>
            {
                context.Request.Scheme = HttpScheme(context.Request.Scheme);
                return next(context);
            });
        }

        return app;
    }

    /// <summary>
    ///     Proxies such as Traefik forward a WebSocket upgrade as <c>wss</c> or <c>ws</c>. It is an HTTP request: map it
    ///     to the HTTP scheme, so a WebSocket through a TLS-terminating proxy counts as HTTPS. Kestrel never sets these
    ///     schemes itself, so only a trusted proxy can have named them.
    /// </summary>
    private static string HttpScheme(string scheme) => scheme switch
    {
        _ when string.Equals(scheme, "wss", StringComparison.OrdinalIgnoreCase) => Uri.UriSchemeHttps,
        _ when string.Equals(scheme, "ws", StringComparison.OrdinalIgnoreCase) => Uri.UriSchemeHttp,
        _ => scheme,
    };
}
