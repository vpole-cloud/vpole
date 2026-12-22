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
        var sources = ArchitectureSources.ProductionCSharp().ToArray();
        var markers = Markers(sources.Select(source => source.Root));
        var violations = sources
            .SelectMany(source =>
                Violations(source.Root, markers)
                    .Select(node => ArchitectureSources.Describe(
                        source,
                        node,
                        "A tenant resource command must not use ASP.NET binding or request types. Map the HTTP request to it in the endpoint.")))
            .Concat(
                ArchitectureSources.ProductionFSharp()
                    .Where(source => markers.Any(marker => source.Text.Contains(marker, StringComparison.Ordinal)))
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
    [InlineData(
        "interface IRedis : ITenantResourceCommand; interface ICache : IRedis; record Apply(CurrentUser User) : ICache;",
        1)]
    [InlineData("record Apply(CurrentUser User) : Base; abstract record Base : ITenantResourceCommand;", 1)]
    [InlineData("abstract record Base(CurrentUser User) : ITenantResourceCommand; record Apply : Base;", 1)]
    [InlineData("interface IOther : ITenantOperation; record Read(CurrentUser User) : IOther;", 0)]
    [InlineData("record Read([FromTenantHeader] string TenantId, CurrentUser User) : ITenantOperation;", 0)]
    public void Rule_finds_binding_only_on_resource_commands(string source, int expected)
    {
        var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        Assert.Equal(expected, Violations(root, Markers([root])).Count());
    }

    /// <summary>The marker with every interface and abstract type that inherits it, directly or not.</summary>
    private static HashSet<string> Markers(IEnumerable<SyntaxNode> roots)
    {
        var inheritable = roots.SelectMany(root => root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            .Where(type => type is InterfaceDeclarationSyntax || type.Modifiers.Any(SyntaxKind.AbstractKeyword))
            .ToArray();
        HashSet<string> markers = [Marker];
        while (inheritable.Count(type => Inherits(type, markers) && markers.Add(type.Identifier.ValueText)) > 0)
        {
        }

        return markers;
    }

    private static bool Inherits(TypeDeclarationSyntax type, HashSet<string> markers) =>
        type.BaseList?.Types.Any(item => markers.Contains(Name(item.Type))) == true;

    private static IEnumerable<SyntaxNode> Violations(SyntaxNode root, HashSet<string> markers) => root
        .DescendantNodes()
        .OfType<TypeDeclarationSyntax>()
        .Where(type => type is not InterfaceDeclarationSyntax && Inherits(type, markers))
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
