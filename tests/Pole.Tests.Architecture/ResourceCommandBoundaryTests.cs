// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     A feature with shared commands changes its resources only through them: an HTTP endpoint and a declaration send
///     the same command, so both entries apply the same rules, audit and events. A declaration may read, and may fence
///     what its plan relies on.
/// </summary>
public sealed class ResourceCommandBoundaryTests
{
    /// <summary>Features whose REST and GitOps mutations are already shared.</summary>
    private static readonly string[] Features = ["RedisServices"];

    private const string CollectionWrite =
        "^(Insert(One|Many)|Update(One|Many)|ReplaceOne|Delete(One|Many)|FindOneAnd(Update|Replace|Delete)|BulkWrite)(Async)?$";

    /// <summary>Services that change something are named after the change; requests carry the same verbs.</summary>
    private const string ChangingService =
        @"^((Persist|Begin|Finalize|Store|Create|Update|Delete|Request|Cascade)[A-Z]\w*(?<!Request|Body)|IQuotaUsageReservation|CommandTransactions)$";

    [Fact]
    public void Entries_change_resources_only_through_commands()
    {
        foreach (var feature in Features)
        {
            var entries = ArchitectureSources.ProductionCSharp()
                .Where(source => IsEntry(source.RelativePath, feature))
                .ToArray();

            Assert.Contains(entries, source => source.RelativePath.Contains("/Endpoints/", StringComparison.Ordinal));
            Assert.Contains(
                entries,
                source => source.RelativePath.Contains("/Declarations/", StringComparison.Ordinal));
            Assert.Empty(entries.SelectMany(Violations));
        }
    }

    [Theory]
    [InlineData("IMongoCollection<Item> items", "RunAsync", "await items.UpdateOneAsync(filter, update);", true)]
    [InlineData("IMongoCollection<Item> items", "RunAsync", "await items.DeleteOneAsync(session, filter);", true)]
    [InlineData("PersistUpdatedItem persist", "RunAsync", "await persist(session, item);", true)]
    [InlineData("RequestResourceDeploymentDeletion delete", "RunAsync", "await delete(session, item);", true)]
    [InlineData("StoreOutboxWrites store", "RunAsync", "await store(session, writes);", true)]
    [InlineData("IMediator mediator", "RunAsync", "await mediator.Send(new DeleteItem());", false)]
    [InlineData("IMongoCollection<Item> items", "RunAsync", "await items.Find(filter).SingleAsync();", false)]
    [InlineData("IMongoCollection<Item> items", "FenceAsync", "await items.UpdateOneAsync(filter, fence);", false)]
    [InlineData("DeleteItemRequest request", "RunAsync", "await Task.CompletedTask;", false)]
    public void Guard_recognizes_a_change_outside_a_command(
        string service,
        string method,
        string statement,
        bool rejected)
    {
        var source = new ArchitectureSource(
            "src/features/Sample/Sample.Application/Declarations/Entry.cs",
            CSharpSyntaxTree.ParseText(
                $$"""
                  internal sealed class Entry({{service}})
                  {
                      public async Task {{method}}() { {{statement}} }
                  }
                  """));

        Assert.Equal(rejected, Violations(source).Any());
    }

    private static bool IsEntry(string path, string feature) =>
        path.StartsWith($"src/features/{feature}/{feature}.Application/Endpoints/", StringComparison.Ordinal) ||
        path.StartsWith($"src/features/{feature}/{feature}.Application/Declarations/", StringComparison.Ordinal);

    private static IEnumerable<string> Violations(ArchitectureSource source)
    {
        var writes = source.Root.DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Where(member => Regex.IsMatch(member.Name.Identifier.ValueText, CollectionWrite) && !IsFence(member));
        var services = source.Root.DescendantNodes()
            .OfType<ParameterSyntax>()
            .Where(parameter => parameter.Type is { } type && Regex.IsMatch(type.ToString(), ChangingService));
        return writes.Concat<SyntaxNode>(services)
            .Select(node => ArchitectureSources.Describe(source, node, $"'{node}' changes a resource without a command"));
    }

    private static bool IsFence(SyntaxNode node) =>
        node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } method &&
        method.Identifier.ValueText.StartsWith("Fence", StringComparison.Ordinal);
}
