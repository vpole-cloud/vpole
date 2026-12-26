// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Telemetry.Domain;

/// <summary>What a destination is and how to reach it. Each destination kind is one case.</summary>
[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(ExternalTelemetrySettings))]
public closed record TelemetryDestinationSettings
{
    /// <summary>Every Secret key the destination reads, distinct and in a stable order.</summary>
    [BsonIgnore]
    public abstract ImmutableArray<TelemetrySecretKey> SecretKeys { get; }
}

/// <summary>An OTLP endpoint outside Pole.</summary>
public sealed record ExternalTelemetrySettings(
    string Endpoint,
    [property: BsonRepresentation(BsonType.String)]
    OtlpProtocol Protocol,
    ImmutableArray<TelemetryHeader> Headers,
    TelemetryTls Tls
) : TelemetryDestinationSettings
{
    [BsonIgnore]
    public override ImmutableArray<TelemetrySecretKey> SecretKeys =>
        Headers.Select(header => header.Value)
            .Concat(Tls is CustomCaTls custom ? [custom.Certificate] : [])
            .Distinct()
            .OrderBy(key => key.SecretId, StringComparer.Ordinal)
            .ThenBy(key => key.Key, StringComparer.Ordinal)
            .ToImmutableArray();

    /// <summary>Validates and normalizes: the order and letter case of header names carry no meaning.</summary>
    public static ExternalTelemetrySettings Create(
        string endpoint,
        OtlpProtocol protocol,
        IEnumerable<TelemetryHeader> headers,
        TelemetryTls tls)
    {
        var ordered = headers.Select(header => header with { Name = header.Name.ToLowerInvariant() })
            .OrderBy(header => header.Name, StringComparer.Ordinal)
            .ToImmutableArray();
        if (!ExternalTelemetryRules.IsValidEndpoint(endpoint, protocol))
            throw new ArgumentException("The OTLP endpoint is invalid for its protocol.", nameof(endpoint));
        if (!ExternalTelemetryRules.MatchesScheme(endpoint, tls))
            throw new ArgumentException("The endpoint scheme does not match the TLS mode.", nameof(tls));
        if (!ExternalTelemetryRules.AreValidHeaderNames(ordered.Select(header => header.Name)))
            throw new ArgumentException("Header names must be valid, distinct and not reserved.", nameof(headers));
        if (!ExternalTelemetryRules.AllowsHeaders(tls) && !ordered.IsEmpty)
            throw new ArgumentException("Secret headers require TLS.", nameof(headers));

        return new ExternalTelemetrySettings(
            new Uri(endpoint, UriKind.Absolute).AbsoluteUri.TrimEnd('/'),
            Enum.IsDefined(protocol) ? protocol : throw new ArgumentOutOfRangeException(nameof(protocol)),
            ordered,
            tls);
    }

    // An immutable array compares by reference, which would make every repeated update look like a change.
    public bool Equals(ExternalTelemetrySettings? other) => other is not null && Endpoint == other.Endpoint &&
        Protocol == other.Protocol && Tls == other.Tls && Headers.SequenceEqual(other.Headers);

    public override int GetHashCode() => HashCode.Combine(Endpoint, Protocol, Tls, Headers.Length);
}

public enum OtlpProtocol
{
    Grpc,
    HttpProtobuf,
}

/// <summary>A request header whose value the collector reads from a tenant Secret.</summary>
public sealed record TelemetryHeader(
    string Name,
    TelemetrySecretKey Value
);

public sealed record TelemetrySecretKey(
    [property: BsonRepresentation(BsonType.ObjectId)]
    string SecretId,
    string Key
)
{
    public static TelemetrySecretKey Create(string secretId, string key) =>
        new(ObjectId.Parse(secretId).ToString(), key);
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(SystemTrustTls), typeof(CustomCaTls), typeof(InsecureTls))]
public closed record TelemetryTls;

/// <summary>TLS verified with the collector's system certificate authorities.</summary>
public sealed record SystemTrustTls : TelemetryTls;

/// <summary>TLS verified with a PEM certificate authority from a tenant Secret.</summary>
public sealed record CustomCaTls(
    TelemetrySecretKey Certificate
) : TelemetryTls;

/// <summary>No TLS at all. Such a destination cannot have headers from a Secret.</summary>
public sealed record InsecureTls : TelemetryTls;
