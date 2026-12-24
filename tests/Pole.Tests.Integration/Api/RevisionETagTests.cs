// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Xunit;

namespace Pole.Tests.Integration.Api;

public sealed class RevisionETagTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    public void Without_a_condition_any_revision_is_accepted(string? header) =>
        Assert.Null(RevisionETag.ParseIfMatch(header));

    [Theory]
    [InlineData("\"7\"", new long[] { 7 })]
    [InlineData("\"7\", \"9\"", new long[] { 7, 9 })]
    [InlineData("\"7\", W/\"9\", \"other\"", new long[] { 7 })]
    // If-Match compares strongly, so a weak tag never matches.
    [InlineData("W/\"7\"", new long[0])]
    [InlineData("\"-7\"", new long[0])]
    [InlineData("\"99999999999999999999\"", new long[0])]
    [InlineData("7", new long[0])]
    [InlineData("\"7", new long[0])]
    public void Only_a_strong_tag_of_a_revision_accepts_it(string header, long[] accepted) =>
        Assert.Equal(accepted, RevisionETag.ParseIfMatch(header)!.Order());
}
