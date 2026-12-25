// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     The project owns only the domain vpole.cloud. A policy selector or a cleanup that spells a key differently from its
///     writer finds nothing and reports no error.
/// </summary>
public sealed partial class KubernetesMetadataKeyTests
{
    /// <summary>The prefix of PoleProblemTypeId, the only identifier that still uses another domain.</summary>
    private const string ProblemTypePrefix = "tag:pole.dev,2026:problem:";

    private static readonly HashSet<string> TextExtensions = new(StringComparer.Ordinal)
    {
        ".cs", ".fs", ".ts", ".tsx", ".js", ".mjs", ".css", ".html", ".json", ".yaml", ".yml", ".tpl", ".md", ".sh",
        ".py", ".props", ".targets", ".csproj", ".fsproj", ".slnx", ".toml", ".conf", ".template", ".txt", ".mts",
    };

    /// <summary>The compiler test proves that a manifest with the former API group is refused.</summary>
    private static readonly (string Path, string Line) RefusedApiVersion = (
        "src/features/GitOps/GitOps.Compiler.Tests/ManifestCompilerTests.cs",
        "[InlineData(\"pole" + ".io/v1alpha1\")]");

    [Fact]
    public void Repository_does_not_use_domains_that_the_project_does_not_own()
    {
        var violations = ArchitectureSources.SourceFiles(ArchitectureSources.RepositoryRoot, "*")
            .Where(path => TextExtensions.Contains(Path.GetExtension(path)) ||
                Path.GetFileName(path).StartsWith("Dockerfile", StringComparison.Ordinal) ||
                Path.GetFileName(path).StartsWith(".env", StringComparison.Ordinal))
            .Select(path => new ArchitectureTextSource(
                Path.GetRelativePath(ArchitectureSources.RepositoryRoot, path).Replace('\\', '/'),
                File.ReadAllText(path)))
            .Where(source => !source.RelativePath.StartsWith("src/api/frontend/dist/", StringComparison.Ordinal))
            .SelectMany(source => source.Lines
                .Where(line =>
                    ForeignDomain().IsMatch(line.Text.Replace(ProblemTypePrefix, "", StringComparison.Ordinal)))
                .Where(line => (source.RelativePath, line.Text.Trim()) != RefusedApiVersion)
                .Select(line => ArchitectureSources.Describe(source, line.Number, line.Text.Trim())))
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Production_code_builds_keys_from_the_shared_prefix()
    {
        string[] owners =
        [
            "src/shared/Kubernetes/PoleMetadataKeys.cs",
            "src/features/GitOps/GitOps.Compiler/SnapshotSchema.cs",
        ];
        var sources = ArchitectureSources.ProductionCSharp()
            .Select(source => new ArchitectureTextSource(source.RelativePath, source.SyntaxTree.ToString()))
            .Concat(ArchitectureSources.ProductionFSharp())
            .Where(source => !source.RelativePath.Contains("Test", StringComparison.Ordinal))
            .ToArray();

        Assert.All(owners, owner => Assert.Contains(sources, source => source.RelativePath == owner));
        var violations = sources.Where(source => !owners.Contains(source.RelativePath))
            .SelectMany(source => source.Lines
                .Where(line => line.Text.Contains("vpole.cloud/", StringComparison.Ordinal))
                .Select(line => ArchitectureSources.Describe(
                    source,
                    line.Number,
                    $"use PoleMetadataKeys: {line.Text.Trim()}")))
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    // A jsonpath expression escapes the dots of a key.
    [GeneratedRegex(@"\bpole\\*\.(io|dev|server)\b")]
    private static partial Regex ForeignDomain();
}
