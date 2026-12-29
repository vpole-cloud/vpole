// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     The part of <see cref="ResourceCommandBoundaryTests" /> that F# sources can prove as text: an entry writes no
///     collection. The tests of the feature check the services that its entries get, on the compiled types.
/// </summary>
public sealed class ResourceCommandFSharpBoundaryTests
{
    private static readonly string[] Entries =
    [
        "src/features/Postgres/Postgres.Application/Declarations/",
        "src/features/Postgres/Postgres.Application/Endpoints/",
    ];

    private static readonly Regex Write = new(
        @"\.\s*(Insert(One|Many)|Update(One|Many)|ReplaceOne|Delete(One|Many)|FindOneAnd(Update|Replace|Delete)|BulkWrite)(Async)?\b");

    private static readonly Regex
        Member = new(@"^\s*(static\s+)?(member|let|abstract|override|default)\s+(?<name>.*)$");

    [Fact]
    public void Entries_write_no_collection()
    {
        foreach (var path in Entries)
        {
            var sources = ArchitectureSources.ProductionFSharp()
                .Where(source => source.RelativePath.StartsWith(path, StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(sources);
            Assert.Empty(sources.SelectMany(Violations));
        }
    }

    [Theory]
    [InlineData("RemoveAsync", "resources.UpdateOneAsync(session, filter, update)", true)]
    [InlineData("RemoveAsync", "resources\n                .ReplaceOneAsync(session, filter, next)", true)]
    [InlineData("RemoveAsync", "resources.DeleteOne(filter)", true)]
    [InlineData("RemoveAsync", "resources.Find(filter).SingleAsync(ct)", false)]
    [InlineData("RemoveAsync", "Builders<Item>.Update.Inc(field, 1L)", false)]
    [InlineData("FenceAsync", "resources.UpdateOneAsync(session, filter, fence)", false)]
    [InlineData("DefenceAsync", "resources.UpdateOneAsync(session, filter, fence)", true)]
    public void Guard_recognizes_a_write_outside_a_command(
        string member,
        string statement,
        bool rejected)
    {
        var source = new ArchitectureTextSource(
            "src/features/Sample/Sample.Application/Declarations/Entry.fs",
            $$"""
              type Entry(resources: IMongoCollection<Item>) =
                  member _.FenceDependenciesAsync() = Task.CompletedTask

                  member _.{{member}}(session, ct) =
                      task {
                          let! result = {{statement}}
                          return result
                      }
              """);

        Assert.Equal(rejected, Violations(source).Any());
    }

    /// <summary>A planning fence is allowed, as in C#: the member that contains the write has a name of a fence.</summary>
    private static IEnumerable<string> Violations(ArchitectureTextSource source)
    {
        var (fence, indent) = (false, int.MaxValue);
        foreach (var (number, line) in source.Lines)
        {
            // Only a declaration at the level of the member, or further out, ends it: a local value does not.
            if (Member.Match(line) is { Success: true } member && line.Length - line.TrimStart().Length is var level &&
                (level <= indent || !fence))
                (fence, indent) = (IsFence(member.Groups["name"].Value), level);
            if (Write.IsMatch(line) && !fence)
                yield return ArchitectureSources.Describe(
                    source,
                    number,
                    $"'{line.Trim()}' changes a resource without a command");
        }
    }

    private static bool IsFence(string declaration) => Regex.IsMatch(declaration, @"^(\w+\.)?Fence\w*");
}
