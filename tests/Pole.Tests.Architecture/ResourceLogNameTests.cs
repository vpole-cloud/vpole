// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
/// Aspire stores a log under the name of the instance, which has a suffix. A read by the plain resource name
/// finds nothing and does not fail. Read the log with <c>LifecycleEvidence.ResourceLines</c> and the resource.
/// </summary>
public sealed class ResourceLogNameTests
{
    [Fact]
    public void E2E_tests_do_not_read_a_log_by_the_plain_resource_name()
    {
        var reads = ArchitectureSources.RepositoryCSharp()
            .Where(source => source.RelativePath.StartsWith("tests/Pole.Tests.E2E/", StringComparison.Ordinal))
            .SelectMany(source => ReadsByName(source.Root)
                .Select(read => ArchitectureSources.Describe(source, read, "reads a log by the plain resource name")))
            .ToArray();

        Assert.Empty(reads);
    }

    [Theory]
    [InlineData("logs.GetAllAsync(\"pole-server\")", true)]
    [InlineData("logs.WatchAsync(\"pole-server\").WithCancellation(ct)", true)]
    [InlineData("logs.GetAllAsync($\"pole-{name}\")", true)]
    [InlineData("logs.WatchAsync(mongo.Name)", true)]
    [InlineData("logs.WatchAsync(server.Resource.Name)", true)]
    [InlineData("logs?.WatchAsync(\"pole-server\")", true)]
    [InlineData("logs.GetAllAsync(resource)", false)]
    [InlineData("logs.WatchAsync(change.ResourceId)", false)]
    [InlineData("notifications.WatchAsync(ct)", false)]
    [InlineData("notifications.WaitForResourceAsync(\"pole-server\", ct)", false)]
    public void Detection_finds_a_literal_and_the_name_of_a_resource(string call, bool expected)
    {
        var root = CSharpSyntaxTree.ParseText($"class T {{ object Read() => {call}; }}").GetRoot();

        Assert.Equal(expected, ReadsByName(root).Any());
    }

    private static IEnumerable<SyntaxNode> ReadsByName(SyntaxNode root) => root.DescendantNodes()
        .OfType<InvocationExpressionSyntax>()
        .Where(call =>
            call.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "GetAllAsync" or "WatchAsync" }
                or MemberBindingExpressionSyntax { Name.Identifier.Text: "GetAllAsync" or "WatchAsync" })
        .Where(call => call.ArgumentList.Arguments.FirstOrDefault()?.Expression is InterpolatedStringExpressionSyntax
            or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression }
            or MemberAccessExpressionSyntax { Name.Identifier.Text: "Name" });
}
