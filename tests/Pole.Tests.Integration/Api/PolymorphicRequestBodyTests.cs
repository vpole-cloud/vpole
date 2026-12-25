// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.GitOps.Application.Endpoints.Sources.Previews;
using Pole.Features.Telemetry.Application.Common;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Api;

/// <summary>Every request body with a polymorphic object answers 400 when its discriminator is missing.</summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class PolymorphicRequestBodyTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Id = "507f1f77bcf86cd799439071";

    [Fact]
    public async Task A_missing_or_unknown_discriminator_is_a_bad_request()
    {
        const string networkSource = """{"workloadConfiguration":{"networkSources":{"entries":{"a":{0}}}}}""";
        const string networkDestination = """{"workloadConfiguration":{"networkDestinations":{"entries":{"a":{0}}}}}""";
        const string trigger = """{"spec":{"handlers":[{"trigger":{0}}]}}""";
        const string settings = """{"settings":{0}}""";
        const string tls = """{"settings":{"kind":"External","tls":{0}}}""";
        (HttpMethod Method, string Path, string Body, string Discriminator)[] requests =
        [
            (HttpMethod.Post, $"gitops/sources/{Id}/previews", "{0}", "intent"),
            (HttpMethod.Post, "platform/deployment-targets", networkSource, "kind"),
            (HttpMethod.Put, $"platform/deployment-targets/{Id}", networkSource, "kind"),
            (HttpMethod.Post, "platform/deployment-targets", networkDestination, "kind"),
            (HttpMethod.Put, $"platform/deployment-targets/{Id}", networkDestination, "kind"),
            (HttpMethod.Post, "function-apps", trigger, "type"),
            (HttpMethod.Put, $"function-apps/{Id}", trigger, "type"),
            (HttpMethod.Post, "telemetry/destinations", settings, "kind"),
            (HttpMethod.Put, $"telemetry/destinations/{Id}", settings, "kind"),
            (HttpMethod.Post, "telemetry/destinations", tls, "mode"),
            (HttpMethod.Put, $"telemetry/destinations/{Id}", tls, "mode"),
            (HttpMethod.Put, "telemetry/bindings", """{"delivery":{0}}""", "kind"),
        ];
        var unexpected = new List<string>();
        foreach (var (method, path, body, discriminator) in requests)
        foreach (var value in new[] { "{}", $$"""{"{{discriminator}}":"Unknown"}""" })
        {
            var json = body.Replace("{0}", value, StringComparison.Ordinal);
            using var request = new HttpRequestMessage(method, $"/api/v1/{path}");
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            request.Headers.Add("X-Test-Platform-Admin", "true");
            using var response = await Client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.BadRequest)
                unexpected.Add($"{method} {path} {json}: {(int)response.StatusCode}");
        }

        Assert.True(unexpected.Count == 0, string.Join(Environment.NewLine, unexpected));
    }

    [Fact]
    public async Task A_discriminator_after_other_properties_is_read()
    {
        using var content = new StringContent(
            """{"expectedRevision":1,"intent":"Detach"}""",
            Encoding.UTF8,
            "application/json");
        using var response = await Client.PostAsync($"/api/v1/gitops/sources/{Id}/previews", content);
        // The body was read: the answer is about the source, which does not exist.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// Finds the abstract types in the JSON body of every mapped endpoint, so a new one is covered without a change here.
    /// </summary>
    [Fact]
    public void Every_abstract_type_of_a_request_body_reports_a_missing_discriminator_as_unreadable_JSON()
    {
        var options = ApiServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var found = new SortedDictionary<string, Type>(StringComparer.Ordinal);
        foreach (var endpoint in ApiServices.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
            if (endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType is { } body)
            {
                var method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.FirstOrDefault();
                FindAbstractTypes(options, body, $"{method} {endpoint.RoutePattern.RawText} body", [], found);
            }

        var list = string.Join(Environment.NewLine, found.Select(item => $"{item.Key}: {item.Value.FullName}"));
        Type[] known =
        [
            typeof(CreateRepositoryPreviewBody),
            typeof(DeploymentTargetNetworkSourceRequestBody),
            typeof(DeploymentTargetNetworkDestinationRequestBody),
            typeof(FunctionTriggerRequest),
            typeof(TelemetryDestinationSettingsDto),
            typeof(TelemetryTlsDto),
            typeof(TelemetryDeliveryInput),
        ];
        var missed = known.Except(found.Values).Select(type => type.Name).ToArray();
        Assert.True(
            missed.Length == 0,
            $"The search no longer finds {string.Join(", ", missed)}. Found:{Environment.NewLine}{list}");

        var failures = found.Where(item => Read(options, item.Value) is not JsonException)
            .Select(item => $"{item.Key}: {item.Value.FullName}: {Read(options, item.Value)?.Message}")
            .ToArray();
        Assert.True(
            failures.Length == 0,
            "These types answer 500 to an object without a discriminator. Declare [JsonPolymorphic] and " +
            $"[JsonDerivedType] on them:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}" +
            $"{Environment.NewLine}All abstract types found:{Environment.NewLine}{list}");
    }

    private static Exception? Read(JsonSerializerOptions options, Type type) =>
        Record.Exception(() => JsonSerializer.Deserialize("{}", type, options));

    private static void FindAbstractTypes(
        JsonSerializerOptions options,
        Type type,
        string path,
        HashSet<Type> visited,
        SortedDictionary<string, Type> found)
    {
        if (!visited.Add(type))
            return;
        var info = options.GetTypeInfo(type);
        if (info.Kind == JsonTypeInfoKind.Object && type.IsAbstract)
            found[path] = type;
        foreach (var property in info.Properties)
            FindAbstractTypes(options, property.PropertyType, $"{path}.{property.Name}", visited, found);
        foreach (var derived in info.PolymorphismOptions?.DerivedTypes ?? [])
            FindAbstractTypes(options, derived.DerivedType, $"{path}<{derived.TypeDiscriminator}>", visited, found);
        if (info.ElementType is { } element)
            FindAbstractTypes(options, element, $"{path}[]", visited, found);
        // Nullable values and F# options hide their value behind a converter.
        if (info.Kind == JsonTypeInfoKind.None && type.IsGenericType)
            foreach (var argument in type.GetGenericArguments())
                FindAbstractTypes(options, argument, path, visited, found);
    }
}
