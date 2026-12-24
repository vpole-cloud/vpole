// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Xunit;

namespace Pole.Tests.Integration.Api;

public sealed class ResourceETagTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    public void Without_a_condition_any_version_is_accepted(string? header) =>
        Assert.Null(ResourceETag.ParseIfMatch(header));

    [Theory]
    [InlineData("\"a.7\"", "a.7")]
    [InlineData("\"a.7\", \"b.9\"", "a.7 b.9")]
    [InlineData("\"a.7\", W/\"a.9\", \"other\"", "a.7")]
    [InlineData("\"a.b.7\"", "a.b.7")]
    // If-Match compares strongly, so a weak tag never matches.
    [InlineData("W/\"a.7\"", "")]
    [InlineData("\"7\"", "")]
    [InlineData("\".7\"", "")]
    [InlineData("\"a.\"", "")]
    [InlineData("\"a.-7\"", "")]
    [InlineData("\"a.99999999999999999999\"", "")]
    [InlineData("a.7", "")]
    [InlineData("\"a.7", "")]
    // An empty header, and "*" next to other tags, are not valid. They must not remove the condition.
    [InlineData("", "")]
    [InlineData(" ", "")]
    [InlineData("\"a.7\", *", "")]
    [InlineData("*, \"a.7\"", "")]
    public void Only_a_strong_tag_of_a_version_accepts_it(string header, string accepted) => Assert.Equal(
        accepted,
        string.Join(
            ' ',
            ResourceETag.ParseIfMatch(header)!.Select(version => $"{version.Id}.{version.Revision}").Order()));
}
