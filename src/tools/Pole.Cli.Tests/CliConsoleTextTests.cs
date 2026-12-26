// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Xunit;

namespace Pole.Cli.Tests;

public sealed class CliConsoleTextTests
{
    [Fact]
    public void Safe_value_replaces_terminal_control_characters_and_truncates_long_values()
    {
        Assert.Equal("tenant?name", CliConsoleText.SafeValue("tenant\nname"));
        Assert.Equal(new string('x', 96) + "…", CliConsoleText.SafeValue(new string('x', 100)));
    }

    [Theory]
    [InlineData("a\u001b[31mb", "a?[31mb")]
    [InlineData("a\u009bb", "a?b")]
    [InlineData("a\u202eb\u200bc", "a?b?c")]
    [InlineData("a\u2028b", "a?b")]
    [InlineData("Київ 🚀", "Київ 🚀")]
    public void Safe_value_replaces_what_a_terminal_would_not_show(string value, string expected) =>
        Assert.Equal(expected, CliConsoleText.SafeValue(value));

    // Not an InlineData case: attribute data cannot hold half of a surrogate pair.
    [Fact]
    public void Safe_value_replaces_half_of_a_surrogate_pair() => Assert.Equal(
        "a\ufffdb",
        CliConsoleText.SafeValue(string.Concat("a", '\ud800'.ToString(), "b")));

    [Fact]
    public void Safe_value_never_cuts_a_character_in_half() => Assert.Equal(
        "a🚀…",
        CliConsoleText.SafeValue("a🚀b", maximumLength: 2));
}
