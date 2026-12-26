// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Tests.FSharpFixtures;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     A tenant resource command is sent by an endpoint and by automation, so it must not depend on an HTTP request.
///     The rule reads compiled types, so it covers C# and F# and everything a command inherits.
/// </summary>
public sealed class ResourceCommandTransportTests
{
    private static readonly HashSet<string> BindingAttributes =
    [
        "AsParametersAttribute", "FromBodyAttribute", "FromFormAttribute", "FromHeaderAttribute", "FromQueryAttribute",
        "FromRouteAttribute", "FromServicesAttribute", "FromKeyedServicesAttribute", "FromTenantHeaderAttribute",
    ];

    private static readonly HashSet<string> TransportTypes =
        ["ClaimsPrincipal", "CurrentUser", "HttpContext", "HttpRequest", "IFormFile"];

    [Fact]
    public void Resource_commands_do_not_use_HTTP_binding()
    {
        var violations = ProductionFeatures.ApplicationAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(typeof(ITenantResourceCommand).IsAssignableFrom)
            .SelectMany(type => Violations(type).Select(member => $"{type.FullName}.{member}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            violations.Length == 0,
            "A tenant resource command must not use ASP.NET binding or request types. Map the HTTP request to it in " +
            "the endpoint." + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData(typeof(PlainCommand))]
    [InlineData(typeof(PlainFSharpCommand))]
    public void A_command_without_HTTP_types_is_accepted(Type command) => Assert.Empty(Violations(command));

    [Theory]
    [InlineData(typeof(BoundParameter), "TenantId")]
    [InlineData(typeof(BoundProperty), "Spec")]
    [InlineData(typeof(UserParameter), "User")]
    [InlineData(typeof(ContextProperty), "Context")]
    [InlineData(typeof(FromConcreteBase), "User")]
    [InlineData(typeof(FromUnmarkedBase), "User")]
    [InlineData(typeof(BoundFSharpCommand), "request")]
    [InlineData(typeof(InheritingFSharpCommand), "request")]
    public void HTTP_types_are_found_on_a_command_and_its_base_types(Type command, string member) =>
        Assert.Equal([member], Violations(command));

    private static string[] Violations(Type command) => Hierarchy(command)
        .SelectMany(type => type.GetConstructors(Declared)
            .SelectMany(constructor => constructor.GetParameters())
            .Where(parameter => Uses(parameter.GetCustomAttributesData(), parameter.ParameterType))
            .Select(parameter => parameter.Name!)
            .Concat(
                type.GetProperties(Declared)
                    .Where(property => Uses(property.GetCustomAttributesData(), property.PropertyType))
                    .Select(property => property.Name)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.DeclaredOnly;

    private static IEnumerable<Type> Hierarchy(Type type)
    {
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
            yield return current;
    }

    private static bool Uses(IEnumerable<CustomAttributeData> attributes, Type type) =>
        attributes.Any(attribute => BindingAttributes.Contains(attribute.AttributeType.Name)) ||
        TransportTypes.Contains(type.Name);

    private abstract record Command : ITenantResourceCommand
    {
        public string? TenantId => null;
        public string ResourceKind => "Widget";
        public string ResourceName => "widget";
        public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
    }

    private sealed record PlainCommand(
        string Spec
    ) : Command;

    private sealed record BoundParameter(
        [FromTenantHeader] string TenantId,
        string ResourceName
    ) : ITenantResourceCommand
    {
        public string ResourceKind => "Widget";
        public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
    }

    private sealed record BoundProperty(
        [property: FromBody] string Spec
    ) : Command;

    private sealed record UserParameter(
        CurrentUser? User
    ) : Command;

    private sealed record ContextProperty : Command
    {
        public HttpContext? Context { get; init; }
    }

    private record ConcreteBase(
        CurrentUser User
    ) : Command;

    private sealed record FromConcreteBase(
        CurrentUser User,
        string Spec
    ) : ConcreteBase(User);

    private record UnmarkedBase
    {
        public CurrentUser? User { get; init; }
    }

    private sealed record FromUnmarkedBase(
        string? TenantId,
        string ResourceName
    ) : UnmarkedBase, ITenantResourceCommand
    {
        public string ResourceKind => "Widget";
        public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
    }
}
