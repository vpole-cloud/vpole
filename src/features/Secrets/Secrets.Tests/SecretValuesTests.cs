// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using FluentValidation.Results;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Contracts;
using Xunit;

namespace Pole.Features.Secrets.Tests;

public sealed class SecretValuesTests
{
    private const string Marker = "never-shown-value";

    private static readonly SecretValues Values = new(new Dictionary<string, string> { ["password"] = Marker });

    private static readonly CreateSecret Creation = new("tenant", "mailer", "demo", "purpose", ["password"], Values);

    private static readonly SupplySecretValues Supply = new(
        "tenant",
        "mailer",
        Values,
        [new ResourceVersion("secret", 1)]);

    [Fact]
    public void Values_and_the_commands_that_carry_them_print_redacted()
    {
        foreach (var printed in new[] { $"{Values}", $"{Creation}", $"{Supply}" })
        {
            Assert.DoesNotContain(Marker, printed, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", printed, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Values_and_the_commands_that_carry_them_cannot_be_serialized()
    {
        foreach (var item in new object[] { Values, Creation, Supply })
            Assert.DoesNotContain(
                Marker,
                Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(item, item.GetType())).ToString(),
                StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Deserialize<SecretValues>(
            $$"""{"password":"{{Marker}}"}"""));
    }

    [Fact]
    public void A_refused_value_is_not_repeated()
    {
        var tooLarge = Marker + new string('x', SecretValues.MaximumTotalBytes);
        SecretValues[] refused =
        [
            new(new Dictionary<string, string>()),
            new(new Dictionary<string, string> { ["password"] = tooLarge }),
            new(new Dictionary<string, string> { [$"{Marker} is no key"] = Marker }),
            new(new Dictionary<string, string> { ["password"] = null! }),
            new(
                Enumerable.Range(0, SecretKeyReferenceRules.MaximumKeys + 1)
                    .ToDictionary(index => $"key-{index}", _ => Marker)),
        ];
        Assert.All(
            refused,
            values =>
            {
                Assert.False(values.AreValid);
                AssertRefused(new SupplySecretValuesValidator().Validate(Supply with { Values = values }));
                AssertRefused(new CreateSecretCommandValidator().Validate(Creation with { Values = values }));
            });
        AssertRefused(new CreateSecretCommandValidator().Validate(Creation with { Keys = ["password", "user"] }));
        AssertRefused(new SupplySecretValuesValidator().Validate(Supply with { Values = null! }));
        AssertRefused(new SupplySecretValuesValidator().Validate(Supply with { ExpectedVersions = null! }));

        Assert.True(new SupplySecretValuesValidator().Validate(Supply).IsValid);
        Assert.True(new CreateSecretCommandValidator().Validate(Creation).IsValid);
        Assert.True(new CreateSecretCommandValidator().Validate(Creation with { Values = null }).IsValid);
    }

    [Fact]
    public void Commands_refuse_incomplete_input()
    {
        var bind = new BindSecret(
            "tenant",
            "mailer",
            "mailer-access",
            new ResourceReference("WebService", "api"),
            ImmutableDictionary<string, string>.Empty);
        Assert.True(new BindSecretCommandValidator().Validate(bind).IsValid);
        foreach (var command in new[]
                 {
                     bind with { Name = "Mailer access" },
                     bind with { Name = null! },
                     bind with { Consumer = null! },
                     bind with { Consumer = new ResourceReference("WebService", null!) },
                     bind with { Consumer = new ResourceReference("WebService", "a\0pi") },
                     bind with { KeyMappings = null! },
                     bind with { KeyMappings = bind.KeyMappings.Add("a", "SAME").Add("b", "SAME") },
                     bind with { KeyMappings = bind.KeyMappings.Add("not a key", "KEY") },
                 })
            Assert.False(new BindSecretCommandValidator().Validate(command).IsValid);

        foreach (var command in new[]
                 {
                     Creation with { Name = "Mailer" },
                     Creation with { Name = null! },
                     Creation with { ResourceGroup = null! },
                     Creation with { Purpose = null! },
                     Creation with { Keys = null! },
                     Creation with { Keys = [], Values = null },
                 })
            Assert.False(new CreateSecretCommandValidator().Validate(command).IsValid);

        var configure = new ConfigureSecret("tenant", "mailer", "purpose", ["password"]);
        Assert.True(new ConfigureSecretValidator().Validate(configure).IsValid);
        Assert.False(new ConfigureSecretValidator().Validate(configure with { Keys = null! }).IsValid);
        Assert.False(new ConfigureSecretValidator().Validate(configure with { Purpose = null! }).IsValid);
        Assert.False(
            new ConfigureSecretBindingValidator()
                .Validate(new ConfigureSecretBinding("tenant", "mailer", "mailer-access", null!))
                .IsValid);
    }

    private static void AssertRefused(ValidationResult result)
    {
        Assert.False(result.IsValid);
        Assert.All(result.Errors, error => Assert.DoesNotContain(Marker, error.ErrorMessage, StringComparison.Ordinal));
    }
}
