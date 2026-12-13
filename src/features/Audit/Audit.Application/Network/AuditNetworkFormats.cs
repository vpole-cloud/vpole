// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections;
using System.Globalization;
using System.Numerics;

namespace Pole.Features.Audit.Application.Network;

/// <summary>
///     Reads the closed set of <see cref="AuditNetworkAttributes" /> from one entry of an MMDB file. The GeoIP2 schema
///     is used by MaxMind GeoIP2/GeoLite2 and DB-IP files, country, city and ASN alike; IPinfo files are flat.
///     Missing fields are simply absent.
/// </summary>
internal static class AuditNetworkFormats
{
    private const string Language = "en";

    public static IEnumerable<(string Name, string? Value)> Attributes(
        AuditNetworkDatabaseFormat format,
        IDictionary<string, object> entry) => format switch
    {
        AuditNetworkDatabaseFormat.GeoIp2 =>
        [
            (AuditNetworkAttributes.ContinentCode, Text(entry, "continent", "code")),
            (AuditNetworkAttributes.CountryCode, Text(entry, "country", "iso_code")),
            (AuditNetworkAttributes.Country, Text(entry, "country", "names", Language)),
            (AuditNetworkAttributes.Region, Text(entry, "subdivisions", 0, "names", Language)),
            (AuditNetworkAttributes.City, Text(entry, "city", "names", Language)),
            (AuditNetworkAttributes.Asn, AsNumber(Text(entry, "autonomous_system_number"))),
            (AuditNetworkAttributes.AsName, Text(entry, "autonomous_system_organization")),
        ],
        AuditNetworkDatabaseFormat.IpInfo =>
        [
            (AuditNetworkAttributes.ContinentCode, Text(entry, "continent_code")),
            (AuditNetworkAttributes.CountryCode, Text(entry, "country_code")),
            (AuditNetworkAttributes.Country, Text(entry, "country")),
            (AuditNetworkAttributes.Asn, AsNumber(Text(entry, "asn"))),
            (AuditNetworkAttributes.AsName, Text(entry, "as_name")),
            (AuditNetworkAttributes.AsDomain, Text(entry, "as_domain")),
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>An AS number as <c>AS15169</c>, whether the file stores a number or the prefixed text.</summary>
    private static string? AsNumber(string? value) =>
        value is null ? null
        : value.StartsWith("AS", StringComparison.OrdinalIgnoreCase) ? "AS" + value[2..]
        : "AS" + value;

    private static string? Text(object? node, params object[] path)
    {
        foreach (var step in path)
            node = (step, node) switch
            {
                (string key, IDictionary<string, object> map) => map.TryGetValue(key, out var child) ? child : null,
                (int index, IList list) => index < list.Count ? list[index] : null,
                _ => null,
            };

        return node switch
        {
            string text => text,
            int or long or uint or ulong or BigInteger => Convert.ToString(node, CultureInfo.InvariantCulture),
            _ => null,
        };
    }
}
