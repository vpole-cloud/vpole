// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.FSharp.Core;

namespace Pole.Tests.Integration.Api;

/// <summary>Finds the types in the JSON body of the mapped endpoints, so a new endpoint is covered by every check.</summary>
internal static class RequestBodyTypes
{
    public static JsonSerializerOptions Json(IServiceProvider services) =>
        services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

    /// <summary>Every type in the body of each endpoint once, with the path of the field that has it.</summary>
    public static IEnumerable<(RouteEndpoint Endpoint, string Path, JsonTypeInfo Type)> Find(IServiceProvider services)
    {
        var options = Json(services);
        foreach (var endpoint in services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
            if (endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType is { } body)
            {
                var method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.FirstOrDefault();
                var path = $"{method} {endpoint.RoutePattern.RawText} body";
                foreach (var (field, type) in Find(options, body, path, []))
                    yield return (endpoint, field, type);
            }
    }

    private static IEnumerable<(string Path, JsonTypeInfo Type)> Find(
        JsonSerializerOptions options,
        Type type,
        string path,
        HashSet<Type> visited)
    {
        // The serializer describes a wrapper around an object as an object without the fields of the wrapped one.
        type = Wrapped(type);
        if (!visited.Add(type))
            return [];
        var info = options.GetTypeInfo(type);
        List<(string Path, Type Type)> parts =
        [
            .. info.Properties.Select(property => ($"{path}.{property.Name}", property.PropertyType)),
            .. (info.PolymorphismOptions?.DerivedTypes ?? []).Select(derived =>
                ($"{path}<{derived.TypeDiscriminator}>", derived.DerivedType)),
        ];
        if (info.ElementType is { } element)
            parts.Add(($"{path}[]", element));
        // Other converters can hide what they read.
        if (info.Kind == JsonTypeInfoKind.None && type.IsGenericType)
            parts.AddRange(type.GetGenericArguments().Select(argument => (path, argument)));
        return [(path, info), .. parts.SelectMany(part => Find(options, part.Type, part.Path, visited))];
    }

    /// <summary>The type inside a nullable value or an F# option.</summary>
    private static Type Wrapped(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() is var wrapper && (wrapper == typeof(Nullable<>) ||
            wrapper == typeof(FSharpOption<>) || wrapper == typeof(FSharpValueOption<>))
            ? Wrapped(type.GetGenericArguments()[0])
            : type;
}
