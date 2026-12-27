// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     The driver leaves a cancelled transaction open, and its documents stay locked for up to about 90 seconds. Only
///     <c>MongoRunTransaction</c> ends it.
/// </summary>
public sealed partial class MongoTransactionBoundaryTests
{
    private const string Owner = "src/shared/Database/MongoTransactionPersistence.cs";

    [Fact]
    public void Production_code_opens_transactions_only_through_MongoRunTransaction()
    {
        var calls = Find(ArchitectureSources.ProductionCSharp(), ArchitectureSources.ProductionFSharp())
            .Where(call => !IsTestProject(call.Path))
            .ToArray();

        // The rule sees nothing when the driver renames its method, so it must find the one allowed call.
        Assert.Contains(calls, call => call.Path == Owner);
        var violations = calls.Where(call => call.Path != Owner).Select(call => call.Message).ToArray();
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("await session.WithTransactionAsync(Run);", 1)]
    [InlineData("await session\n    .WithTransactionAsync<bool>(\n        Run);", 2)]
    [InlineData("session.WithTransaction(Run);", 1)]
    [InlineData("session\n    .StartTransaction();", 2)]
    public void Direct_call_in_CSharp_is_found(string statement, int line)
    {
        var call = Assert.Single(
            Find([new ArchitectureSource("Feature.cs", CSharpSyntaxTree.ParseText(statement))], []));

        Assert.StartsWith($"Feature.cs:{line}:", call.Message);
        Assert.Contains("use MongoRunTransaction", call.Message);
    }

    [Theory]
    [InlineData("let! _ = session.WithTransactionAsync(run)", 1)]
    [InlineData("let! _ =\n    session\n        .WithTransactionAsync(\n            run)", 3)]
    [InlineData("session.StartTransaction()", 1)]
    public void Direct_call_in_FSharp_is_found(string statement, int line)
    {
        var call = Assert.Single(Find([], [new ArchitectureTextSource("Feature.fs", statement)]));

        Assert.StartsWith($"Feature.fs:{line}:", call.Message);
        Assert.Contains("use MongoRunTransaction", call.Message);
    }

    private static IEnumerable<(string Path, string Message)>
        Find(IEnumerable<ArchitectureSource> csharp, IEnumerable<ArchitectureTextSource> fsharp) => csharp
        .SelectMany(source =>
            source.Root
                .DescendantNodes()
                .OfType<SimpleNameSyntax>()
                .Where(name => DriverTransaction().IsMatch(name.Identifier.ValueText))
                .Select(name => (source.RelativePath,
                    ArchitectureSources.Describe(source, name, Advice(name.Identifier.ValueText)))))
        .Concat(
            fsharp.SelectMany(source => source.Lines.SelectMany(line => DriverTransaction()
                .Matches(line.Text)
                .Select(match => (source.RelativePath,
                    ArchitectureSources.Describe(source, line.Number, Advice(match.Value)))))));

    private static string Advice(string method) =>
        $"use MongoRunTransaction instead of the driver's {method}, which leaves a cancelled transaction open";

    private static bool IsTestProject(string path) => path.Split('/')[..^1]
        .Any(segment => segment.EndsWith(".Testing", StringComparison.Ordinal) ||
            segment.EndsWith(".Tests", StringComparison.Ordinal) ||
            segment.Contains(".Tests.", StringComparison.Ordinal));

    [GeneratedRegex(@"\b(WithTransaction(Async)?|StartTransaction)\b")]
    private static partial Regex DriverTransaction();
}
