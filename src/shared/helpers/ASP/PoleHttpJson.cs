// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Pole.ASP.Helpers;

/// <summary>The JSON wire contract for Pole HTTP APIs.</summary>
public static class PoleHttpJson
{
    public static IServiceCollection AddPoleHttpJson(this IServiceCollection services)
    {
        services.ConfigureHttpJsonOptions(options => Configure(options.SerializerOptions));
        return services;
    }

    public static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        return options;
    }

    private static void Configure(JsonSerializerOptions options)
    {
        // Register only on the HTTP options: persistence, events and external protocols own
        // their serialization contracts independently. Preserve the declared enum names.
        if (!options.Converters.Any(converter => converter is HttpEnumConverter))
            options.Converters.Insert(0, new HttpEnumConverter());

        // Wrap the resolvers in place: whatever else configures the options keeps its resolver and its order.
        var resolvers = options.TypeInfoResolverChain;
        if (resolvers.Count == 0)
            resolvers.Add(new DefaultJsonTypeInfoResolver());
        for (var index = 0; index < resolvers.Count; index++)
            if (resolvers[index] is not RequiredDiscriminatorResolver)
                resolvers[index] = new RequiredDiscriminatorResolver(resolvers[index]);
    }

    private sealed class HttpEnumConverter() : JsonStringEnumConverter(allowIntegerValues: false);

    /// <summary>
    /// Makes a missing type discriminator unreadable JSON, which HTTP binding answers with 400. The serializer
    /// creates the abstract base type only when it found no discriminator, and otherwise fails with a
    /// <see cref="NotSupportedException" />, which looks like a server error. Writing does not create objects.
    /// </summary>
    private sealed class RequiredDiscriminatorResolver(
        IJsonTypeInfoResolver inner
    ) : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            var info = inner.GetTypeInfo(type, options);
            if (type.IsAbstract && info is
                {
                    Kind: JsonTypeInfoKind.Object, CreateObject: null, PolymorphismOptions: { } polymorphism,
                })
            {
                var discriminator = polymorphism.TypeDiscriminatorPropertyName;
                info.CreateObject = () => throw new JsonException(
                    $"The type discriminator '{discriminator}' is required.");
            }

            return info;
        }
    }
}
