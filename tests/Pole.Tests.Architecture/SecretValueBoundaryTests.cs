// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     The plain values of a Secret travel in one type, from the command of a user to the encryption. A Git declaration,
///     an outcome, an event or an audit record that could hold them would sooner or later store or show them.
/// </summary>
public sealed class SecretValueBoundaryTests
{
    private const string Application = "src/features/Secrets/Secrets.Application/";
    private const string Encryption = Application + "EncryptSecretVersion.cs";

    /// <summary>Every file that may name the type. A new one is added here deliberately.</summary>
    private static readonly string[] Carriers =
    [
        Encryption,
        Application + "Commands/CreateSecret.cs",
        Application + "Commands/SecretCommandRules.cs",
        Application + "Commands/SupplySecretValues.cs",
        Application + "Endpoints/CreateSecret.cs",
        Application + "Endpoints/SupplySecretValues.cs",
        Application + "Secrets/PersistCreatedSecret.cs",
        Application + "Values/PersistRotatedSecret.cs",
        Application + "Values/SecretRotation.cs",
        Application + "Values/SecretValues.cs",
    ];

    [Fact]
    public void Only_the_way_from_a_user_to_the_encryption_carries_values() => Assert.Equal(
        Carriers.Order(StringComparer.Ordinal),
        ArchitectureSources.RuntimeApplicationCSharp()
            .Where(source => Names(source, "SecretValues"))
            .Select(source => source.RelativePath)
            .Order(StringComparer.Ordinal));

    [Fact]
    public void Only_the_encryption_reveals_values() => Assert.Equal(
        [Encryption],
        ArchitectureSources.RuntimeApplicationCSharp()
            .Where(source => source.RelativePath.StartsWith(Application, StringComparison.Ordinal) &&
                Names(source, "Reveal"))
            .Select(source => source.RelativePath));

    [Theory]
    [InlineData("sealed record Outcome(SecretValues Values);", true)]
    [InlineData("sealed record Outcome(IReadOnlyList<SecretValues> Values);", true)]
    [InlineData("sealed record Outcome(ManagedSecretValues Values);", false)]
    [InlineData("/* SecretValues */ sealed record Outcome;", false)]
    public void Guard_recognizes_the_type(string source, bool expected) => Assert.Equal(
        expected,
        Names(new ArchitectureSource("Sample.cs", CSharpSyntaxTree.ParseText(source)), "SecretValues"));

    private static bool Names(ArchitectureSource source, string name) => source.Root
            .DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Any(identifier => identifier.Identifier.ValueText == name) ||
        source.RelativePath.EndsWith($"/{name}.cs", StringComparison.Ordinal);
}
