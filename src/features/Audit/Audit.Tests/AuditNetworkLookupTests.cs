// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Application.Network;
using Pole.Features.Audit.Domain;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class AuditNetworkLookupTests : IDisposable
{
    private static readonly DateTime Built = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Directory.CreateTempSubdirectory("pole-audit-mmdb-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void Attributes_merge_in_database_order_and_name_the_sources_that_supplied_them()
    {
        var city = Database("city.mmdb", "DBIP-City-Lite", ("81.2.69.0/24", GeoIp2City("London")));
        var asn = Database(
            "asn.mmdb",
            "GeoLite2-ASN",
            ("81.2.69.0/24", Map(("autonomous_system_number", 20712u), ("autonomous_system_organization", "A&A"))));
        var ipinfo = Database(
            "ipinfo.mmdb",
            "ipinfo lite",
            ("81.2.69.0/24",
                Map(
                    ("country", "Britain"),
                    ("country_code", "GB"),
                    ("asn", "AS20712"),
                    ("as_name", "Andrews"),
                    ("as_domain", "aa.net.uk"))));
        var lookup = Lookup(
            Settings(city, AuditNetworkDatabaseFormat.GeoIp2, "DB-IP", "IP Geolocation by DB-IP", "https://db-ip.com"),
            Settings(asn, AuditNetworkDatabaseFormat.GeoIp2, "MaxMind"),
            Settings(ipinfo, AuditNetworkDatabaseFormat.IpInfo, "IPinfo"));

        var network = lookup.Find(IPAddress.Parse("81.2.69.160"))!;

        Assert.Equal(
            [
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.ContinentCode, "EU", 0),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.CountryCode, "GB", 0),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.Country, "United Kingdom", 0),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.Region, "England", 0),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.City, "London", 0),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.Asn, "AS20712", 1),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.AsName, "A&A", 1),
                new AuditNetworkAttributeRecord(AuditNetworkAttributes.AsDomain, "aa.net.uk", 2),
            ],
            network.Attributes);
        Assert.Equal(
            [
                new AuditNetworkSourceRecord(
                    "DB-IP",
                    "DBIP-City-Lite",
                    Built,
                    "IP Geolocation by DB-IP",
                    "https://db-ip.com"),
                new AuditNetworkSourceRecord("MaxMind", "GeoLite2-ASN", Built, null, null),
                new AuditNetworkSourceRecord("IPinfo", "ipinfo lite", Built, null, null),
            ],
            network.Sources);
    }

    [Fact]
    public void A_database_that_adds_nothing_is_not_a_source()
    {
        var first = Database("first.mmdb", "first", ("81.2.69.0/24", Map(("country_code", "GB"))));
        var second = Database("second.mmdb", "second", ("81.2.69.0/24", Map(("country_code", "FR"))));
        var lookup = Lookup(
            Settings(first, AuditNetworkDatabaseFormat.IpInfo, "First"),
            Settings(second, AuditNetworkDatabaseFormat.IpInfo, "Second"));

        var network = lookup.Find(IPAddress.Parse("81.2.69.1"))!;

        Assert.Equal(
            [new AuditNetworkAttributeRecord(AuditNetworkAttributes.CountryCode, "GB", 0)],
            network.Attributes);
        Assert.Equal("First", Assert.Single(network.Sources).Provider);
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.1.10")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.0.5")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:10.1.2.3")]
    public void Addresses_that_are_not_public_are_not_looked_up(string address)
    {
        var path = Database(
            "private.mmdb",
            "test",
            ("10.0.0.0/8", Map(("country_code", "XX"))),
            ("192.168.0.0/16", Map(("country_code", "XX"))),
            ("fd00::/8", Map(("country_code", "XX"))));

        Assert.Null(Lookup(Settings(path, AuditNetworkDatabaseFormat.IpInfo, "Test")).Find(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("81.2.69.7", "GB")]
    [InlineData("::ffff:81.2.69.7", "GB")]
    [InlineData("2a02:8010::1", "DE")]
    [InlineData("8.8.8.8", null)]
    public void Ipv4_mapped_and_ipv6_addresses_are_looked_up(string address, string? countryCode)
    {
        var path = Database(
            "mixed.mmdb",
            "test",
            ("81.2.69.0/24", Map(("country_code", "GB"))),
            ("2a02:8010::/32", Map(("country_code", "DE"))));

        var lookup = Lookup(Settings(path, AuditNetworkDatabaseFormat.IpInfo, "Test"));

        var network = lookup.Find(IPAddress.Parse(address));

        Assert.Equal(countryCode, network?.Attributes.Single().Value);
    }

    [Fact]
    public void A_changed_file_is_read_again_and_a_missing_or_broken_one_keeps_its_last_version()
    {
        var path = Database("reload.mmdb", "v1", ("81.2.69.0/24", Map(("country_code", "GB"))));
        var lookup = Lookup(Settings(path, AuditNetworkDatabaseFormat.IpInfo, "Test"));
        var address = IPAddress.Parse("81.2.69.7");
        Assert.Equal("GB", CountryCode());

        Database("reload.mmdb", "v2", ("81.2.69.0/24", Map(("country_code", "IE"))));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal("IE", CountryCode());

        File.WriteAllText(path, "not a database");
        Assert.Equal("IE", CountryCode());

        File.Delete(path);
        Assert.Equal("IE", CountryCode());

        string? CountryCode() => lookup.Find(address)?.Attributes.Single().Value;
    }

    [Fact]
    public void A_file_behind_a_symbolic_link_is_read_again_when_its_target_changes()
    {
        var target = Database("target.mmdb", "v1", ("81.2.69.0/24", Map(("country_code", "GB"))));
        var link = Path.Combine(_directory, "current.mmdb");
        File.CreateSymbolicLink(link, target);
        var lookup = Lookup(Settings(link, AuditNetworkDatabaseFormat.IpInfo, "Test"));
        var address = IPAddress.Parse("81.2.69.7");
        Assert.Equal("GB", lookup.Find(address)?.Attributes.Single().Value);

        Database("target.mmdb", "v2", ("81.2.69.0/24", Map(("country_code", "IE"))));
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal("IE", lookup.Find(address)?.Attributes.Single().Value);
    }

    [Fact]
    public void Without_databases_nothing_is_looked_up() => Assert.Null(Lookup().Find(IPAddress.Parse("81.2.69.7")));

    [Fact]
    public void Database_text_is_cleaned_and_shortened()
    {
        var path = Database(
            "text.mmdb",
            "test",
            ("81.2.69.0/24", Map(("as_name", "Name\u0007 " + new string('n', 300)), ("asn", "20712"))));

        var attributes = Lookup(Settings(path, AuditNetworkDatabaseFormat.IpInfo, "Test"))
            .Find(IPAddress.Parse("81.2.69.7"))!.Attributes;

        Assert.Equal("AS20712", attributes.Single(item => item.Name == AuditNetworkAttributes.Asn).Value);
        var name = attributes.Single(item => item.Name == AuditNetworkAttributes.AsName).Value;
        Assert.Equal(AuditNetworkLookup.MaximumValueLength, name.Length);
        Assert.StartsWith("Name nnn", name, StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_is_never_shortened_inside_a_character()
    {
        var path = Database(
            "emoji.mmdb",
            "test",
            ("81.2.69.0/24", Map(("as_name", new string('a', AuditNetworkLookup.MaximumValueLength - 1) + "😀"))));

        var name = Lookup(Settings(path, AuditNetworkDatabaseFormat.IpInfo, "Test")).Find(IPAddress.Parse("81.2.69.7"))!
            .Attributes.Single()
            .Value;

        Assert.Equal(new string('a', AuditNetworkLookup.MaximumValueLength - 1), name);
    }

    internal static Dictionary<string, object> GeoIp2City(string city) => Map(
        ("continent", Map(("code", "EU"), ("names", Map(("en", "Europe"))))),
        ("country", Map(("iso_code", "GB"), ("names", Map(("en", "United Kingdom"), ("de", "Großbritannien"))))),
        ("subdivisions", new List<object> { Map(("iso_code", "ENG"), ("names", Map(("en", "England")))) }),
        ("city", Map(("names", Map(("en", city))))));

    internal static Dictionary<string, object> Map(params (string Key, object Value)[] entries) =>
        entries.ToDictionary(entry => entry.Key, entry => entry.Value);

    internal static AuditNetworkDatabaseSettings Settings(
        string path,
        AuditNetworkDatabaseFormat format,
        string provider,
        string? attribution = null,
        string? attributionUrl = null) => new()
    {
        Path = path,
        Format = format,
        Provider = provider,
        Attribution = attribution,
        AttributionUrl = attributionUrl,
    };

    internal static AuditNetworkLookup Lookup(params AuditNetworkDatabaseSettings[] databases) => new(
        new AuditSettings { Network = new AuditNetworkSettings { Databases = [.. databases] } },
        NullLogger<AuditNetworkLookup>.Instance);

    private string Database(
        string name,
        string databaseType,
        params (string Network, IDictionary<string, object> Data)[] networks)
    {
        var path = Path.Combine(_directory, name);
        MmdbTestFile.Write(path, databaseType, Built, networks);
        return path;
    }
}
