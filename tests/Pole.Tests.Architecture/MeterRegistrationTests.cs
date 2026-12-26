// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

public sealed class MeterRegistrationTests
{
    private const string MeterName = "MeterName";

    /// <summary>A meter that ServiceDefaults does not add records values that never reach an exporter.</summary>
    [Fact]
    public void Every_Pole_meter_is_registered_for_export()
    {
        var sources = ArchitectureSources.ProductionCSharp()
            .Where(source => !source.RelativePath.Contains(".Tests/", StringComparison.Ordinal))
            .ToArray();
        var declared = sources.SelectMany(source => source.Root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            .Where(variable => variable.Identifier.ValueText == MeterName)
            .Select(variable => Literal(variable.Initializer?.Value))
            .ToHashSet(StringComparer.Ordinal);
        var registered = sources.Single(source => source.RelativePath == "src/api/ServiceDefaults/Extensions.cs")
            .Root
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddMeter" })
            .SelectMany(call => call.ArgumentList.Arguments)
            .Select(argument => Literal(argument.Expression))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Pole.Outbox", declared);
        Assert.Equal([], declared.Except(registered).Order(StringComparer.Ordinal));
    }

    /// <summary>The test above finds a meter by its constant, so no meter may be created without one.</summary>
    [Fact]
    public void Every_Pole_meter_takes_its_name_from_a_MeterName_constant()
    {
        var violations = ArchitectureSources.ProductionCSharp()
            .Where(source => !source.RelativePath.Contains(".Tests/", StringComparison.Ordinal))
            .SelectMany(source => source.Root
                .DescendantNodes()
                .OfType<BaseObjectCreationExpressionSyntax>()
                .Where(creation => CreatesMeter(creation) &&
                    creation.ArgumentList?.Arguments.FirstOrDefault()?.Expression is not IdentifierNameSyntax
                    {
                        Identifier.ValueText: MeterName,
                    })
                .Select(creation => ArchitectureSources.Describe(source, creation, "name the meter with MeterName")))
            .Concat(
                ArchitectureSources.ProductionFSharp()
                    .SelectMany(source => source.Lines
                        .Where(line => line.Text.Contains("new Meter(", StringComparison.Ordinal))
                        .Select(line => ArchitectureSources.Describe(source, line.Number, "declare the meter in C#"))))
            .ToArray();

        Assert.Equal([], violations);
    }

    private static bool CreatesMeter(BaseObjectCreationExpressionSyntax creation) => creation switch
    {
        ObjectCreationExpressionSyntax explicitType => explicitType.Type.ToString() == "Meter",
        _ => creation.Parent?.Parent?.Parent is VariableDeclarationSyntax declaration &&
            declaration.Type.ToString() == "Meter",
    };

    private static string Literal(ExpressionSyntax? expression) => expression is LiteralExpressionSyntax literal
        ? literal.Token.ValueText
        : throw new InvalidOperationException($"Meter names must be string literals, not '{expression}'.");
}
