// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Backups.Domain;
using Xunit;

namespace Pole.Features.Backups.Tests;

public sealed class BackupNameTests
{
    public static TheoryData<string?, bool> Names =>
        new()
        {
            { "a", true },
            { "archives", true },
            { "orders--nightly-2", true },
            { new string('a', BackupName.MaximumLength), true },
            { null, false },
            { "", false },
            { " ", false },
            { "-", false },
            { "1archive", false },
            { "archives-", false },
            { "Archives", false },
            { "archives_1", false },
            { "\u0430rchives", false }, // A Cyrillic letter that looks like "a".
            { "archives\n", false },
            { new string('a', BackupName.MaximumLength + 1), false },
        };

    [Theory]
    [MemberData(nameof(Names))]
    public void A_destination_or_a_policy_has_a_short_technical_name(string? name, bool valid) =>
        Assert.Equal(valid, BackupName.IsValid(name));
}
