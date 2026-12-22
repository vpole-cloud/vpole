// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers;
using System.Text;

namespace Pole.Features.Telemetry.Domain;

/// <summary>Rules of an external OTLP endpoint, shared by the factory and the request validators.</summary>
public static class ExternalTelemetryRules
{
    public const int MaximumEndpointLength = 2048;
    public const int MaximumHeaders = 16;
    public const int MaximumHeaderNameLength = 128;

    private static readonly SearchValues<char> TokenCharacters =
        SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    // The exporter or the transport owns these; a tenant value would break or redirect the request.
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "accept-encoding", "connection", "content-encoding", "content-length", "content-type", "expect", "host",
        "keep-alive", "proxy-authorization", "proxy-connection", "te", "trailer", "transfer-encoding", "upgrade",
    };

    /// <summary>
    ///     An absolute HTTP(S) URL without credentials, query or fragment. gRPC addresses a host, so only OTLP over
    ///     HTTP may have a path.
    /// </summary>
    public static bool IsValidEndpoint(string? endpoint, OtlpProtocol protocol) =>
        endpoint is { Length: > 0 and <= MaximumEndpointLength } &&
        Ascii.IsValid(endpoint) && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.IsWellFormedOriginalString() && uri.Scheme is "https" or "http" &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        (protocol == OtlpProtocol.HttpProtobuf || uri.AbsolutePath == "/");

    /// <summary>A TLS mode needs an https endpoint and <see cref="InsecureTls" /> an http one.</summary>
    public static bool MatchesScheme(string? endpoint, TelemetryTls tls) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == tls switch
        {
            SystemTrustTls or CustomCaTls => Uri.UriSchemeHttps,
            InsecureTls => Uri.UriSchemeHttp,
        };

    /// <summary>Header values come from a Secret and must not travel in clear text.</summary>
    public static bool AllowsHeaders(TelemetryTls tls) => tls switch
    {
        SystemTrustTls or CustomCaTls => true,
        InsecureTls => false,
    };

    public static bool AreValidHeaderNames(IEnumerable<string?> names)
    {
        var values = names.ToArray();
        return values.Length <= MaximumHeaders && values.All(IsValidHeaderName) &&
            values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Length;
    }

    private static bool IsValidHeaderName(string? name) =>
        name is { Length: > 0 and <= MaximumHeaderNameLength } && !name.AsSpan().ContainsAnyExcept(TokenCharacters) &&
        !ReservedHeaders.Contains(name) && !name.StartsWith("grpc-", StringComparison.OrdinalIgnoreCase);
}
