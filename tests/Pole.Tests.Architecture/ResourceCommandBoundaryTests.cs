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

    /// <summary>
    ///     What an entry may be given besides its own types: a named read or planning fence, the mediator, and the shared
    ///     services that plan, authorize or record a Git operation. Anything else might change a resource, so a new
    ///     service is added here deliberately.
    /// </summary>
    private const string AllowedService =
        @"^((Load|Find|Resolve|Select|Fence)[A-Z]\w*|IMongoCollection<\w+>|IMediator|IActorContext|AuthorizedNames|ITenantPermissionEvaluator|IGitOpsMutations|IGitOperationCommands|IGitLifecyclePlanGuard|MongoRunTransaction)$";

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
            var own = DeclaredTypes(entries);
            Assert.Empty(entries.SelectMany(entry => Violations(entry, own)));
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
    [InlineData("ItemProvisioning provisioning", "RunAsync", "await provisioning.StartAsync();", true)]
    [InlineData("LoadItem load", "RunAsync", "await load(id);", false)]
    [InlineData("ItemPlanner planner", "RunAsync", "await planner.PlanAsync();", false)]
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

                  internal sealed class ItemPlanner;
                  """));

        Assert.Equal(rejected, Violations(source, DeclaredTypes([source])).Any());
    }

    private static bool IsEntry(string path, string feature) =>
        path.StartsWith($"src/features/{feature}/{feature}.Application/Endpoints/", StringComparison.Ordinal) ||
        path.StartsWith($"src/features/{feature}/{feature}.Application/Declarations/", StringComparison.Ordinal);

    private static HashSet<string> DeclaredTypes(IEnumerable<ArchitectureSource> entries) => entries
        .SelectMany(source => source.Root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        .Select(type => type.Identifier.ValueText)
        .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Violations(ArchitectureSource source, HashSet<string> own)
    {
        var writes = source.Root.DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Where(member => Regex.IsMatch(member.Name.Identifier.ValueText, CollectionWrite) && !IsFence(member));
        var services = source.Root.DescendantNodes()
            .OfType<ParameterSyntax>()
            .Where(parameter => IsInjected(parameter) && parameter.Type?.ToString() is { } type &&
                !own.Contains(type) && !Regex.IsMatch(type, AllowedService));
        return writes.Concat<SyntaxNode>(services)
            .Select(node => ArchitectureSources.Describe(source, node, $"'{node}' may change a resource without a command"));
    }

    /// <summary>A constructor parameter of a class, or a <c>[FromServices]</c> parameter of a route.</summary>
    private static bool IsInjected(ParameterSyntax parameter) =>
        parameter.Parent?.Parent is ClassDeclarationSyntax or ConstructorDeclarationSyntax ||
        parameter.AttributeLists.SelectMany(list => list.Attributes)
            .Any(attribute => attribute.Name.ToString() == "FromServices");

    private static bool IsFence(SyntaxNode node) =>
        node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } method &&
        method.Identifier.ValueText.StartsWith("Fence", StringComparison.Ordinal);
}
