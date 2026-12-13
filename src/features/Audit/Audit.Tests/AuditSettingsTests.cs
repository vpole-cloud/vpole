// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Contracts;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class AuditSettingsTests
{
    [Fact]
    public void Retention_defaults_to_365_days()
    {
        using var services = Build(new Dictionary<string, string?>());

        services.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(365, services.GetRequiredService<AuditSettings>().RetentionDays);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3650")]
    public void Retention_within_range_is_accepted(string days)
    {
        using var services = Build(new Dictionary<string, string?> { ["Audit:RetentionDays"] = days });

        services.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(int.Parse(days), services.GetRequiredService<AuditSettings>().RetentionDays);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3651")]
    [InlineData("-1")]
    public void Retention_outside_range_prevents_startup(string days)
    {
        using var services = Build(new Dictionary<string, string?> { ["Audit:RetentionDays"] = days });

        var error = Assert.Throws<OptionsValidationException>(() =>
            services.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("Audit:RetentionDays must be between 1 and 3650.", error.Message);
    }

    [Fact]
    public void Network_databases_bind_their_format_names()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var services = Build(
                new Dictionary<string, string?>
                {
                    ["Audit:Network:Databases:0:Path"] = path,
                    ["Audit:Network:Databases:0:Format"] = "geoip2",
                    ["Audit:Network:Databases:0:Provider"] = "DB-IP",
                    ["Audit:Network:Databases:0:Attribution"] = "IP Geolocation by DB-IP",
                    ["Audit:Network:Databases:0:AttributionUrl"] = "https://db-ip.com",
                    ["Audit:Network:Databases:1:Path"] = path,
                    ["Audit:Network:Databases:1:Format"] = "ipinfo",
                    ["Audit:Network:Databases:1:Provider"] = "IPinfo",
                });

            services.GetRequiredService<IStartupValidator>().Validate();

            Assert.Equal(
                [AuditNetworkDatabaseFormat.GeoIp2, AuditNetworkDatabaseFormat.IpInfo],
                services.GetRequiredService<AuditSettings>().Network.Databases.Select(database => database.Format));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Incomplete_network_databases_prevent_startup()
    {
        using var services = Build(
            new Dictionary<string, string?>
            {
                ["Audit:Network:Databases:0:Provider"] = "",
                ["Audit:Network:Databases:0:AttributionUrl"] = "ftp://db-ip.com",
                ["Audit:Network:Databases:1:Path"] = "/nonexistent/pole-audit.mmdb",
                ["Audit:Network:Databases:1:Format"] = "ipinfo",
                ["Audit:Network:Databases:1:Provider"] = "IPinfo",
            });

        var error = Assert.Throws<OptionsValidationException>(() =>
            services.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains("Audit:Network:Databases:0:Path is required.", error.Message);
        Assert.Contains("Audit:Network:Databases:0:Format must be geoip2 or ipinfo.", error.Message);
        Assert.Contains("Audit:Network:Databases:0:Provider is required", error.Message);
        Assert.Contains(
            "Audit:Network:Databases:0:AttributionUrl must be an absolute http or https URL.",
            error.Message);
        Assert.Contains(
            "Audit:Network:Databases:1:Path '/nonexistent/pole-audit.mmdb' does not name a readable file.",
            error.Message);
    }

    [Fact]
    public void Records_of_other_audit_trails_expire_with_the_audit_retention()
    {
        using var services = Build(new Dictionary<string, string?> { ["Audit:RetentionDays"] = "30" });
        var occurred = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        var expiry = services.GetRequiredService<AuditRecordExpiry>();

        Assert.Equal(occurred.AddDays(30), expiry(occurred));
    }

    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddAuditFeature(configuration).BuildServiceProvider();
    }
}
