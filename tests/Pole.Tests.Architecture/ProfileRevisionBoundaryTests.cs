// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     Profile values are fixed at creation, so only the catalogs need a profile revision, to detect concurrent
///     edits. A copy in a placement, declaration or archive would bring back lookups by revision.
/// </summary>
public sealed class ProfileRevisionBoundaryTests
{
    private const string ProfileRevisionName = @"\b\w*(?:Profile|StoragePolicy|ComputePolicy)Revision\b";

    private static readonly string[] Catalogs = ["ComputeProfiles", "StorageProfiles"];

    [Fact]
    public void Only_the_profile_catalogs_know_a_profile_revision()
    {
        var sources = FeatureSources()
            .Where(source => !Catalogs.Any(catalog => source.RelativePath.StartsWith(
                $"src/features/{catalog}/",
                StringComparison.Ordinal)))
            .ToArray();

        Assert.NotEmpty(sources);
        Assert.Empty(Violations(sources, ProfileRevisionName));
    }

    [Fact]
    public void Profile_contracts_do_not_offer_a_revision()
    {
        var sources = FeatureSources()
            .Where(source => Catalogs.Any(catalog => source.RelativePath.StartsWith(
                $"src/features/{catalog}/{catalog}.Contracts/",
                StringComparison.Ordinal)))
            .ToArray();

        Assert.NotEmpty(sources);
        Assert.Empty(Violations(sources, @"\b\w*Revision\b"));
    }

    [Theory]
    [InlineData("long ComputeProfileRevision", true)]
    [InlineData("long ProfileRevision", true)]
    [InlineData("StoragePolicyRevision: int64", true)]
    [InlineData("long PolicyRevision", false)]
    [InlineData("long ResourceRevision", false)]
    public void Guard_recognizes_profile_revision_names(string text, bool rejected)
    {
        var source = new ArchitectureTextSource("src/features/Sample/Sample.Domain/Placement.cs", text);

        Assert.Equal(rejected, Violations([source], ProfileRevisionName).Any());
    }

    private static IEnumerable<ArchitectureTextSource> FeatureSources() => ArchitectureSources.ProductionCSharp()
        .Select(source => new ArchitectureTextSource(source.RelativePath, source.Root.ToFullString()))
        .Concat(ArchitectureSources.ProductionFSharp())
        .Where(source => source.RelativePath.StartsWith("src/features/", StringComparison.Ordinal));

    private static IEnumerable<string> Violations(IEnumerable<ArchitectureTextSource> sources, string pattern) =>
        from source in sources
        from line in source.Lines
        where Regex.IsMatch(line.Text, pattern)
        select ArchitectureSources.Describe(source, line.Number, line.Text.Trim());
}
