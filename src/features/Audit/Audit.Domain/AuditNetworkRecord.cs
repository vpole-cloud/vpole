// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Audit.Domain;

/// <summary>
///     What the operator's IP databases said about the client address when the record was written. Each attribute
///     names the source it came from; the first configured database that knows an attribute supplies it.
/// </summary>
public sealed record AuditNetworkRecord(
    ImmutableList<AuditNetworkAttributeRecord> Attributes,
    ImmutableList<AuditNetworkSourceRecord> Sources
);

/// <summary>One attribute, named from <see cref="AuditNetworkAttributes" />, and the index of its source.</summary>
public sealed record AuditNetworkAttributeRecord(
    string Name,
    string Value,
    int Source
);

/// <summary>
///     A database that supplied attributes: the operator's provider name and attribution, and the database's own
///     type and build time, so that a record still credits the data it used after the database changes.
/// </summary>
public sealed record AuditNetworkSourceRecord(
    string Provider,
    string Database,
    DateTime BuiltAtUtc,
    [property: BsonIgnoreIfNull]
    string? Attribution,
    [property: BsonIgnoreIfNull]
    string? AttributionUrl
);

/// <summary>The closed set of network attribute names, in display order.</summary>
public static class AuditNetworkAttributes
{
    public const string ContinentCode = "continentCode";
    public const string CountryCode = "countryCode";
    public const string Country = "country";
    public const string Region = "region";
    public const string City = "city";
    public const string Asn = "asn";
    public const string AsName = "asName";
    public const string AsDomain = "asDomain";

    public static ImmutableArray<string> All { get; } =
        [ContinentCode, CountryCode, Country, Region, City, Asn, AsName, AsDomain];
}
