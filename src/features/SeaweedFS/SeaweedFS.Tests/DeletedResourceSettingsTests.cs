// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Retention;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class DeletedResourceSettingsTests
{
    [Fact]
    public void Deleted_data_is_kept_for_seven_days_without_a_setting() =>
        Assert.Equal(TimeSpan.FromDays(7), Load([]).Retention);

    [Fact]
    public void Configured_time_is_used() => Assert.Equal(
        TimeSpan.FromDays(30),
        Load(new() { ["DeletedResources:Retention"] = "30.00:00:00" }).Retention);

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-1.00:00:00")]
    public void Time_that_is_not_positive_is_refused(string retention)
    {
        var error = Assert.Throws<OptionsValidationException>(() =>
            Load(new() { ["DeletedResources:Retention"] = retention }));

        Assert.Equal("DeletedResources:Retention must be positive.", error.Message);
    }

    private static DeletedResourceSettings Load(Dictionary<string, string?> values)
    {
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build())
            .AddDeletedResourceRetention()
            .BuildServiceProvider();
        return services.GetRequiredService<IOptions<DeletedResourceSettings>>().Value;
    }
}
