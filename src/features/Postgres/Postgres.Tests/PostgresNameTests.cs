// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Postgres.Domain;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresNameTests
{
    public static TheoryData<string?, bool> Names =>
        new()
        {
            { "a", true },
            { "database", true },
            { "orders--db-2", true },
            { new string('a', PostgresName.MaximumLength), true },
            { null, false },
            { "", false },
            { " ", false },
            { "-", false },
            { "1database", false },
            { "-database", false },
            { "database-", false },
            { "Database", false },
            { "database_1", false },
            { "orders/db", false },
            { "d\u0430tabase", false }, // A Cyrillic letter that looks like "a".
            { "database\n", false },
            { new string('a', PostgresName.MaximumLength + 1), false },
        };

    [Theory]
    [MemberData(nameof(Names))]
    public void A_cluster_has_a_short_technical_name(string? name, bool valid) =>
        Assert.Equal(valid, PostgresName.IsValid(name));
}
