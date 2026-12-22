// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>A command that a worker also sends cannot take its input or its user from an HTTP request.</summary>
public sealed class ResourceCommandTransportTests
{
    private const string Marker = "ITenantResourceCommand";

    private static readonly HashSet<string> BindingAttributes =
    [
        "AsParameters", "FromBody", "FromForm", "FromHeader", "FromQuery", "FromRoute", "FromServices",
        "FromTenantHeader",
    ];

    private static readonly HashSet<string> TransportTypes =
        ["ClaimsPrincipal", "CurrentUser", "HttpContext", "HttpRequest", "IFormFile"];

    [Fact]
    public void Resource_commands_do_not_use_HTTP_binding()
    {
        var violations = ArchitectureSources.ProductionCSharp()
            .SelectMany(source =>
                Violations(source.Root)
                    .Select(node => ArchitectureSources.Describe(
                        source,
                        node,
                        "A tenant resource command must not use ASP.NET binding or request types. Map the HTTP request to it in the endpoint.")))
            .Concat(
                ArchitectureSources.ProductionFSharp()
                    .Where(source => source.Text.Contains(Marker, StringComparison.Ordinal))
                    .SelectMany(source => source.Lines
                        .Where(line => BindingAttributes.Any(name =>
                            line.Text.Contains($"[<{name}", StringComparison.Ordinal)))
                        .Select(line => ArchitectureSources.Describe(
                            source,
                            line.Number,
                            "Keep a tenant resource command in a file without ASP.NET binding."))))
            .ToArray();
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("record Apply(string TenantId, Spec Spec) : IMediatorRequest<Outcome>, ITenantResourceCommand;", 0)]
    [InlineData("record Apply([FromTenantHeader] string TenantId) : ITenantResourceCommand;", 1)]
    [InlineData("record Apply([property: FromBodyAttribute] Spec Spec) : ITenantResourceCommand;", 1)]
    [InlineData("record Apply(string TenantId, CurrentUser User) : ITenantResourceCommand;", 1)]
    [InlineData("record Apply(string TenantId, CurrentUser? User) : ITenantResourceCommand;", 1)]
    [InlineData("class Apply : ITenantResourceCommand { [FromRoute] public string Id { get; init; } }", 1)]
    [InlineData("class Apply : ITenantResourceCommand { public HttpContext Context { get; init; } }", 1)]
    [InlineData("record Read([FromTenantHeader] string TenantId, CurrentUser User) : ITenantOperation;", 0)]
    public void Rule_finds_binding_only_on_resource_commands(string source, int expected)
    {
        var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        Assert.Equal(expected, Violations(root).Count());
    }

    private static IEnumerable<SyntaxNode> Violations(SyntaxNode root) => root.DescendantNodes()
        .OfType<TypeDeclarationSyntax>()
        .Where(type => type is not InterfaceDeclarationSyntax &&
            type.BaseList?.Types.Any(item => Name(item.Type) == Marker) == true)
        .SelectMany(type => (type.ParameterList?.Parameters ?? [])
            .Cast<SyntaxNode>()
            .Concat(type.Members.OfType<PropertyDeclarationSyntax>()))
        .Where(member => member switch
        {
            ParameterSyntax parameter => Binds(parameter.AttributeLists, parameter.Type),
            PropertyDeclarationSyntax property => Binds(property.AttributeLists, property.Type),
            _ => false,
        });

    private static bool Binds(SyntaxList<AttributeListSyntax> attributes, TypeSyntax? type) =>
        attributes.SelectMany(list => list.Attributes)
            .Any(attribute => BindingAttributes.Contains(
                Name(attribute.Name) is var name && name.EndsWith("Attribute", StringComparison.Ordinal)
                    ? name[..^"Attribute".Length]
                    : name)) || (type is not null && TransportTypes.Contains(Name(type)));

    private static string Name(TypeSyntax type) => type switch
    {
        NullableTypeSyntax nullable => Name(nullable.ElementType),
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => type.ToString(),
    };
}
