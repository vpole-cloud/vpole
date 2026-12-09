// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Features.Audit.Application;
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

    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddAuditFeature(configuration).BuildServiceProvider();
    }
}
