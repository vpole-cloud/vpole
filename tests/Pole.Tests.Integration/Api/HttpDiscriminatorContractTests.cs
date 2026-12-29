// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Pole.ASP.Helpers;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.GitOps.Application.Endpoints.Sources.Previews;
using Pole.Features.Telemetry.Application.Common;
using Xunit;

namespace Pole.Tests.Integration.Api;

/// <summary>What the shared HTTP JSON options do with a polymorphic body that has no type discriminator.</summary>
public sealed class HttpDiscriminatorContractTests
{
    [Theory]
    [InlineData("/shape", "{}")]
    [InlineData("/shape", """{"radius":1}""")]
    [InlineData("/shape", """{"kind":"Nope"}""")]
    [InlineData("/nested", """{"optional":{}}""")]
    [InlineData("/nested", """{"list":[{"kind":"Circle","radius":1},{}]}""")]
    [InlineData("/nested", """{"map":{"a":{}}}""")]
    public async Task A_body_without_a_known_discriminator_is_an_unreadable_request(string path, string body)
    {
        await using var app = await StartApp();
        using var client = app.GetTestClient();
        using var response = await client.PostAsync(path, Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        // As for any other unreadable JSON outside Development, so no .NET type name can leak.
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/shape", """{"kind":"Circle","radius":1}""")]
    [InlineData("/nested", """{"optional":null,"list":null,"map":null}""")]
    [InlineData("/concrete", """{"name":"base"}""")]
    [InlineData("/concrete", """{"kind":"Special","size":2,"name":"special"}""")]
    [InlineData("/preview", """{"intent":"Detach","expectedRevision":3}""")]
    [InlineData("/network-source", """{"kind":"Cidr","cidr":"10.0.0.0/8"}""")]
    [InlineData("/network-destination", """{"kind":"Cidr","cidrs":["10.0.0.0/8"],"ports":[443]}""")]
    [InlineData("/trigger", """{"type":"http","route":"hello","methods":["GET"],"exposure":"Internal"}""")]
    [InlineData(
        "/telemetry-settings",
        """{"kind":"External","endpoint":"https://otlp.test","protocol":"Grpc","headers":[],"tls":{"mode":"SystemTrust"}}""")]
    [InlineData("/telemetry-delivery", """{"kind":"OptedOut"}""")]
    public async Task Valid_bodies_are_read_and_written_unchanged(string path, string body)
    {
        await using var app = await StartApp();
        using var client = app.GetTestClient();
        using var response = await client.PostAsync(path, Json(body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/handler-failure")]
    [InlineData("/undeclared")]
    public async Task Other_unsupported_operations_stay_server_errors(string path)
    {
        await using var app = await StartApp();
        using var client = app.GetTestClient();
        // The test server rethrows what no middleware handles; a real server answers 500.
        await Assert.ThrowsAsync<NotSupportedException>(() => client.PostAsync(path, Json("{}")));
    }

    [Fact]
    public void Repeated_registration_changes_nothing_and_keeps_a_configured_resolver()
    {
        var configured = new ShapeResolver();
        IJsonTypeInfoResolver[] once = [];
        var services = new ServiceCollection();
        services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, configured));
        services.AddPoleHttpJson();
        services.ConfigureHttpJsonOptions(options => once = options.SerializerOptions.TypeInfoResolverChain.ToArray());
        services.AddPoleHttpJson();
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

        Assert.Equal(2, once.Length);
        Assert.Equal(once, options.TypeInfoResolverChain, ReferenceEqualityComparer.Instance);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Shape>("{}", options));
        Assert.Equal(1, configured.Calls);
    }

    [Fact]
    public void Default_JSON_options_keep_the_serializer_behavior() =>
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Deserialize<Shape>("{}"));

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private static async Task<WebApplication> StartApp()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Services.AddPoleHttpJson();
        var app = builder.Build();
        app.MapPost("/shape", (Shape body) => body);
        app.MapPost("/nested", (Nested body) => body);
        app.MapPost("/concrete", (Concrete body) => body);
        app.MapPost("/undeclared", (Undeclared body) => body);
        app.MapPost("/handler-failure", string (Nested _) => throw new NotSupportedException("From the handler."));
        app.MapPost("/preview", (CreateRepositoryPreviewBody body) => body);
        app.MapPost("/network-source", (DeploymentTargetNetworkSourceRequestBody body) => body);
        app.MapPost("/network-destination", (DeploymentTargetNetworkDestinationRequestBody body) => body);
        app.MapPost("/trigger", (FunctionTriggerRequest body) => body);
        app.MapPost("/telemetry-settings", (TelemetryDestinationSettingsDto body) => body);
        app.MapPost("/telemetry-delivery", (TelemetryDeliveryInput body) => body);
        await app.StartAsync();
        return app;
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Circle), "Circle")]
    public abstract record Shape;

    public sealed record Circle(
        int Radius
    ) : Shape;

    public sealed record Nested(
        Shape? Optional,
        IReadOnlyList<Shape>? List,
        Dictionary<string, Shape>? Map
    );

    /// <summary>A base type that can be created, so its discriminator is optional.</summary>
    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Special), "Special")]
    public record Concrete(
        string Name
    );

    public sealed record Special(
        string Name,
        int Size
    ) : Concrete(Name);

    /// <summary>An abstract body without declared types: a mistake in the server, not in the request.</summary>
    public abstract record Undeclared;

    private sealed class ShapeResolver : IJsonTypeInfoResolver
    {
        private readonly DefaultJsonTypeInfoResolver inner = new();

        public int Calls { get; private set; }

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (type != typeof(Shape))
                return null;
            Calls++;
            return inner.GetTypeInfo(type, options);
        }
    }
}
