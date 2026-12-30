// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.ASP.Helpers;
using Pole.Features.Events.Abstractions;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceBoundarySerializationTests
{
    [Fact]
    public void Pending_image_DTO_has_no_placeholder_and_request_metadata_cannot_supply_delivery_authority()
    {
        var configurationId = ObjectId.GenerateNewId().ToString();
        var spec = WebServiceTestData.CreateSpec() with
        {
            Image = WebServiceImageFactory.Pending(configurationId),
        };
        var dto = spec.ToDto();
        Assert.Null(dto.Image);
        Assert.Equal("PendingSourceBuild", dto.ImageAuthority!.Mode);
        Assert.Equal(configurationId, dto.ImageAuthority.ConfigurationId);
        var restored = JsonSerializer.Deserialize<WebServiceSpecDto>(JsonSerializer.Serialize(dto))!;
        Assert.Null(restored.Image);
        Assert.Equal(dto.ImageAuthority, restored.ImageAuthority);

        var direct = WebServiceTestData.CreateSpec();
        var artifact = DeliveredSourceBuildImage.Create(
            configurationId,
            Assert.IsType<ImageInfo>(direct.Image),
            "sha256:" + new string('a', 64),
            ObjectId.GenerateNewId().ToString(),
            1);
        var deliveredDto = (direct with { Image = artifact }).ToDto();
        Assert.Equal(artifact.Digest, deliveredDto.ImageAuthority!.Digest);
        Assert.Equal(new ImageInfoDto("docker.io", "nginx", "1.27"), deliveredDto.Image);
        Assert.DoesNotContain("secretName", JsonSerializer.Serialize(deliveredDto), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Logical_references_round_trip_HTTP_BSON_and_legacy_missing_fields_default_empty()
    {
        var id = ObjectId.GenerateNewId().ToString();
        var config = new WebServiceConfigDto
        {
            EnvironmentVariables = ImmutableDictionary<string, string>.Empty,
            PortMappings = [],
            ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReferenceDto>.Empty.Add(
                "PGHOST",
                new ConnectionEnvironmentReferenceDto(id, "Host")),
            SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReferenceDto>.Empty.Add(
                "PGPASSWORD",
                new SecretEnvironmentReferenceDto(id, "password")),
        };
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var restored = JsonSerializer.Deserialize<WebServiceConfigDto>(
            json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(id, restored.ConnectionEnvironmentReferences["PGHOST"].ConnectionId);
        Assert.Equal("password", restored.SecretEnvironmentReferences["PGPASSWORD"].Key);
        var domain = new WebServiceConfig
        {
            EnvironmentVariables = ImmutableDictionary<string, string>.Empty,
            PortMappings = [],
            ConnectionEnvironmentReferences = ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty.Add(
                "PGHOST",
                new ConnectionEnvironmentReference(id, "Host", null)),
            SecretEnvironmentReferences = ImmutableDictionary<string, SecretEnvironmentReference>.Empty.Add(
                "PGPASSWORD",
                new SecretEnvironmentReference(id, "password")),
        };
        var bson = domain.ToBsonDocument();
        var roundTrip = BsonSerializer.Deserialize<WebServiceConfig>(bson);
        Assert.Equal(id, roundTrip.ConnectionEnvironmentReferences["PGHOST"].ConnectionId);
        Assert.Equal("password", roundTrip.SecretEnvironmentReferences["PGPASSWORD"].Key);
        Assert.DoesNotContain("KubernetesName", bson.ToJson());
        bson.Remove("ConnectionEnvironmentReferences");
        bson.Remove("SecretEnvironmentReferences");
        var legacy = BsonSerializer.Deserialize<WebServiceConfig>(bson);
        Assert.Empty(legacy.ConnectionEnvironmentReferences);
        Assert.Empty(legacy.SecretEnvironmentReferences);
    }

    [Fact]
    public void Metrics_are_off_when_absent_and_use_the_default_path()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.SerializeToNode(WebServiceTestData.CommandSpec(), options)!.AsObject();
        json.Remove("metrics");
        Assert.Null(json.Deserialize<WebServiceCommandSpec>(options)!.Metrics);

        json["metrics"] = new JsonObject { ["port"] = 9090 };
        var declared = json.Deserialize<WebServiceCommandSpec>(options)!.ToDomain(
            new UnboundSourceBuildImage(),
            ImmutableDictionary<string, SecretEnvironmentReference>.Empty,
            ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty);
        Assert.Equal(new WebServiceMetrics(9090, "/metrics"), declared.Metrics);
        Assert.Equal(new WebServiceMetricsDto(9090), declared.ToDto().Metrics);
        Assert.Equal(new WebServiceMetricsSnapshot(9090, "/metrics"), declared.ToSnapshot().Metrics);
        Assert.Equal(declared.Metrics, declared.ToSnapshot().ToDomain().Metrics);

        var stored = declared.ToBsonDocument();
        Assert.Equal(declared.Metrics, BsonSerializer.Deserialize<WebServiceSpec>(stored).Metrics);
        stored.Remove("Metrics");
        Assert.Null(BsonSerializer.Deserialize<WebServiceSpec>(stored).Metrics);
    }

    [Theory]
    [InlineData(0, "/metrics", "Metrics.Port")]
    [InlineData(65536, "/metrics", "Metrics.Port")]
    [InlineData(9090, null, "Metrics.Path")]
    [InlineData(9090, "", "Metrics.Path")]
    [InlineData(9090, "metrics", "Metrics.Path")]
    [InlineData(9090, "/metrics?format=text", "Metrics.Path")]
    [InlineData(9090, "/metrics#top", "Metrics.Path")]
    [InlineData(9090, "/my metrics", "Metrics.Path")]
    [InlineData(9090, "/metrics\n", "Metrics.Path")]
    public void Metrics_need_a_real_port_and_a_plain_path(
        int port,
        string? path,
        string field)
    {
        var result = new WebServiceCommandSpecValidator().Validate(
            WebServiceTestData.CommandSpec() with { Metrics = new WebServiceMetricsDto(port, path!) });

        Assert.Equal(field, Assert.Single(result.Errors).PropertyName);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public void Metrics_path_length_is_limited(int length, bool valid) => Assert.Equal(
        valid,
        new WebServiceCommandSpecValidator().Validate(
                WebServiceTestData.CommandSpec() with
                {
                    Metrics = new WebServiceMetricsDto(9090, "/" + new string('a', length - 1)),
                })
            .IsValid);

    [Theory]
    [InlineData("collision")]
    [InlineData("secret-key")]
    [InlineData("invalid-kind")]
    [InlineData("unexpected-key")]
    public void Reference_validation_rejects_collisions_and_invalid_field_shapes(string failure)
    {
        var config = new WebServiceConfiguration(
            ImmutableDictionary<string, string>.Empty,
            [],
            ImmutableDictionary<string, WebServiceSecretKey>.Empty,
            ImmutableDictionary<string, WebServiceConnectionValue>.Empty.Add(
                "HOST",
                new WebServiceConnectionValue("database", "Host")));
        Assert.True(IsValid(config));

        Assert.False(
            IsValid(
                failure switch
                {
                    "collision" => config with
                    {
                        EnvironmentVariables = config.EnvironmentVariables.Add("HOST", "literal"),
                    },
                    "secret-key" => config with
                    {
                        SecretEnvironmentReferences = config.SecretEnvironmentReferences.Add(
                            "PASSWORD",
                            new WebServiceSecretKey("database-password", "not/a/key")),
                    },
                    "invalid-kind" => WithHost(new WebServiceConnectionValue("database", "Address")),
                    _ => WithHost(new WebServiceConnectionValue("database", "Host", "database")),
                }));

        WebServiceConfiguration WithHost(WebServiceConnectionValue value) => config with
        {
            ConnectionEnvironmentReferences = config.ConnectionEnvironmentReferences!.SetItem("HOST", value),
        };

        static bool IsValid(WebServiceConfiguration config) => new WebServiceCommandSpecValidator()
            .Validate(WebServiceTestData.CommandSpec() with { Config = config })
            .IsValid;
    }

    [Fact]
    public void CreateRequest_OmittedExposureDefaultsPrivate_AndNumericEnumsAreRejected()
    {
        var webJsonOptions = PoleHttpJson.CreateSerializerOptions();
        var omitted = JsonSerializer.Deserialize<CreateWebServiceRequestBody>("{}", webJsonOptions);

        Assert.NotNull(omitted);
        Assert.Equal(WebServiceExposureMode.Private, omitted.Exposure);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CreateWebServiceRequestBody>(
            "{\"exposure\":1}",
            webJsonOptions));
    }

    [Fact]
    public void CreateRequest_PublicValidationSafelyRejectsMissingSpecAndNonTcpRoute()
    {
        var validator = new CreateWebServiceValidator();
        var valid = new CreateWebService(
            WebServiceTestData.TenantId,
            "api",
            "applications",
            WebServiceCreationMode.Image,
            WebServiceTestData.CommandSpec(),
            [],
            WebServiceExposureMode.Public,
            Replicas: 1);
        var spec = valid.Spec;

        Assert.True(validator.Validate(valid).IsValid);
        Assert.False(validator.Validate(valid with { Spec = null! }).IsValid);
        Assert.False(validator.Validate(valid with { Spec = spec with { Config = null! } }).IsValid);
        Assert.False(
            validator.Validate(
                    valid with
                    {
                        Spec = spec with
                        {
                            Config = spec.Config with
                            {
                                PortMappings = [new PortMappingDto(80, "8080", "UDP", "http")],
                            },
                        },
                    })
                .IsValid);
    }

    [Theory]
    [InlineData(WebServiceCreationMode.Image, false)]
    [InlineData(WebServiceCreationMode.SourceBuild, true)]
    public void A_creation_names_an_image_exactly_when_no_build_delivers_it(WebServiceCreationMode mode, bool image)
    {
        var command = new CreateWebService(
            WebServiceTestData.TenantId,
            "api",
            "applications",
            mode,
            WebServiceTestData.CommandSpec(),
            [],
            WebServiceExposureMode.Private,
            Replicas: 1);
        var without = command with { Spec = command.Spec with { Image = null } };
        var validator = new CreateWebServiceValidator();

        Assert.False(validator.Validate(image ? command : without).IsValid);
        Assert.True(validator.Validate(image ? without : command).IsValid);
    }

    [Fact]
    public void EventOwnedSnapshots_PreserveThePublishedJsonShape()
    {
        var probe = new WebServiceProbeConfigSnapshot("/health", "8080", 5);
        var spec = new WebServiceSpecSnapshot(
            new WebServiceImageInfoSnapshot("docker.io", "nginx", "1.27"),
            new WebServiceConfigSnapshot(
                ImmutableDictionary<string, string>.Empty.Add("ASPNETCORE_ENVIRONMENT", "Development"),
                [new PortMappingSnapshot(80, "8080", "TCP", "http")]),
            Autoscaling: null,
            Probes: new WebServiceProbeSpecSnapshot(probe, probe, probe));
        var @event = new WebServiceCreatedEvent(
            "web-service-1",
            "api",
            "resource-group-1",
            "isolation-scope-1",
            1,
            WebServiceLifecycleState.Active,
            spec,
            new WebServiceExposureSnapshot("Public", "api"),
            ImmutableHashSet.Create("production"),
            new WebServiceDesiredDeploymentSnapshot("deployment-1", "target-1", 1, 1, ["api.example.com"]))
        {
            EventCore = new EventCore
            {
                TenantId = WebServiceTestData.TenantId,
                OccurredOn = new DateTime(2026, 8, 9, 10, 0, 0, DateTimeKind.Utc),
                TraceId = "trace-1",
                CorrelationId = "correlation-1",
            },
        };

        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(@event, EventExtensions.SerializerOptions));
        var root = payload.RootElement;

        Assert.Equal("api.example.com", root.GetProperty("deployment").GetProperty("hostnames")[0].GetString());
        Assert.Equal("Public", root.GetProperty("exposure").GetProperty("mode").GetString());
        var startup = root.GetProperty("spec").GetProperty("probes").GetProperty("startup");
        Assert.Equal("/health", startup.GetProperty("path").GetString());
        Assert.Equal("8080", startup.GetProperty("port").GetString());
        Assert.Equal(5, startup.GetProperty("initialDelaySeconds").GetInt32());
        Assert.Equal(3, startup.GetProperty("failureThreshold").GetInt32());

        var eventOwnedProbeShape = JsonSerializer.SerializeToNode(spec.Probes, EventExtensions.SerializerOptions);
        var previousSharedProbeShape = JsonSerializer.SerializeToNode(
            WebServiceTestData.CreateSpec().Probes,
            EventExtensions.SerializerOptions);
        Assert.True(JsonNode.DeepEquals(previousSharedProbeShape, eventOwnedProbeShape));
    }

    [Fact]
    public void DomainOwnedReleaseSpec_PreservesThePersistedBsonShape()
    {
        var release = WebServiceReleaseFactory.CreatePending(
            WebServiceTestData.TenantId,
            "web-service-1",
            1,
            WebServiceReleaseAction.Create,
            "test-user",
            "test-user@example.test",
            WebServiceTestData.CreateSpec(),
            new WebServiceReleaseDeployment(
                "deployment-1",
                "target-1",
                1,
                1,
                WebServiceReleaseDeploymentOutcome.Pending,
                null,
                null,
                null),
            "trace-1",
            "correlation-1",
            new WebServiceReleaseFactory.CreateOptions(
                ObjectId.GenerateNewId().ToString(),
                new DateTime(2026, 8, 9, 10, 0, 0, DateTimeKind.Utc)),
            WebServiceExposure.Create(WebServiceExposureMode.Public));

        var document = release.ToBsonDocument();
        var spec = document["Spec"].AsBsonDocument;
        Assert.Equal(release.Spec.Image, BsonSerializer.Deserialize<WebServiceRelease>(document).Spec.Image);
        var image = spec["Image"].AsBsonDocument;
        var probes = spec["Probes"].AsBsonDocument;
        var startup = probes["Startup"].AsBsonDocument;

        Assert.Equal("docker.io", image["Server"].AsString);
        Assert.False(spec.Contains("Replicas"));
        Assert.Equal("/health", startup["Path"].AsString);
        Assert.Equal("8080", startup["Port"].AsString);
        Assert.Equal(5, startup["InitialDelaySeconds"].AsInt32);
        Assert.Equal(3, startup["FailureThreshold"].AsInt32);
    }
}
