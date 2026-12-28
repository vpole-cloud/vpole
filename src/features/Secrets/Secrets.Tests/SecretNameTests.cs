// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Domain;
using Xunit;

namespace Pole.Features.Secrets.Tests;

public sealed class SecretNameTests
{
    public static TheoryData<string?, bool> Names =>
        new()
        {
            { "a", true },
            { "database-password", true },
            { "orders--cache-2", true },
            { new string('a', SecretName.MaximumLength), true },
            { null, false },
            { "", false },
            { "-", false },
            { "1database", false },
            { "-database", false },
            { "database-", false },
            { "Database", false },
            { "database_1", false },
            { "database password", false },
            { "\u0430dmin", false }, // A Cyrillic letter that looks like "a".
            { "database\n", false },
            { new string('a', SecretName.MaximumLength + 1), false },
            // Names that vPole generates: a binding's ID and the credentials of providers.
            { "6b3090c2b291b17648c00349", false },
            { "seaweedfs-6b3090c2b291b17648c00349", false },
            { "pg-db-6b3090c2b291b17648c00349-credentials", false },
            { "postgres-6b3090c2b291b17648c00349-credentials", false },
        };

    [Theory]
    [MemberData(nameof(Names))]
    public void A_chosen_name_is_a_short_technical_name(string? name, bool valid) =>
        Assert.Equal(valid, SecretName.IsValid(name));

    /// <summary>A new Secret and a new binding follow the rule. The Secret of a binding can have a generated, longer name.</summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public void Commands_apply_the_rule_to_new_names_only(int length, bool valid)
    {
        var name = new string('a', length);
        Assert.Equal(
            valid,
            new CreateSecretCommandValidator().Validate(new CreateSecret("tenant", name, "group", "", ["KEY"]))
                .IsValid);
        Assert.Equal(
            valid,
            new BindSecretCommandValidator().Validate(
                    new BindSecret(
                        "tenant",
                        new string('a', 45),
                        name,
                        new ResourceReference("WebService", "api"),
                        ImmutableDictionary<string, string>.Empty))
                .IsValid);
    }
}
