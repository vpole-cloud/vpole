// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.Events.Abstractions;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryDestinationTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TelemetrySecretKey Token = TelemetrySecretKey.Create("507f1f77bcf86cd7994390aa", "token");
    private static readonly TelemetrySecretKey Ca = TelemetrySecretKey.Create("507f1f77bcf86cd7994390ab", "ca.crt");

    [Fact]
    public void BSON_preserves_identity_and_every_settings_variant()
    {
        TelemetryTls[] modes = [new SystemTrustTls(), new CustomCaTls(Ca), new InsecureTls()];
        foreach (var tls in modes)
        {
            var destination = Create(
                External(tls: tls, headers: tls is InsecureTls ? [] : [new("authorization", Token)]));
            var bson = destination.ToBsonDocument();
            Assert.Equal(BsonType.ObjectId, bson["_id"].BsonType);
            Assert.Equal(BsonType.ObjectId, bson["ResourceGroupId"].BsonType);
            Assert.Equal("Grpc", bson["Settings"]["Protocol"].AsString);
            Assert.False(bson["Settings"].AsBsonDocument.Contains("SecretKeys"));
            Assert.Equal(destination, BsonSerializer.Deserialize<TelemetryDestination>(bson));
        }
    }

    [Fact]
    public void Changed_settings_advance_the_revision_and_keep_the_identity()
    {
        var destination = Create(External());
        var changed = destination.ChangeSettings(External("https://other.example"), CreatedAt.AddMinutes(1));
        Assert.Equal(2, changed.Revision);
        Assert.Equal(new TelemetryTimestamps(CreatedAt, CreatedAt.AddMinutes(1)), changed.Timestamps);
        Assert.Equal(
            destination with { Settings = changed.Settings, Revision = 2, Timestamps = changed.Timestamps },
            changed);
    }

    [Fact]
    public void Equal_settings_in_another_header_order_and_case_are_not_a_change()
    {
        var destination = Create(External(headers: [new("DD-API-KEY", Token), new("authorization", Token)]));
        var repeated = External("https://otlp.example/", [new("Authorization", Token), new("dd-api-key", Token)]);
        Assert.Same(destination, destination.ChangeSettings(repeated, CreatedAt.AddHours(1)));
    }

    [Fact]
    public void A_change_needs_a_UTC_time_after_creation()
    {
        var destination = Create(External());
        Assert.Throws<ArgumentException>(() => destination.ChangeSettings(
            External("https://other.example"),
            CreatedAt.AddMinutes(-1)));
        Assert.Throws<ArgumentException>(() => destination.ChangeSettings(
            External("https://other.example"),
            DateTime.SpecifyKind(CreatedAt.AddMinutes(1), DateTimeKind.Unspecified)));
    }

    [Fact]
    public void Secret_keys_are_distinct_and_include_the_custom_certificate()
    {
        var settings = External(headers: [new("b", Token), new("a", Token)], tls: new CustomCaTls(Ca));
        Assert.Equal([Token, Ca], settings.SecretKeys.ToArray());
    }

    [Theory]
    [InlineData("https://otlp.example", OtlpProtocol.Grpc, true)]
    [InlineData("https://otlp.example:4317", OtlpProtocol.Grpc, true)]
    [InlineData("https://otlp.example/otlp", OtlpProtocol.Grpc, false)]
    [InlineData("https://otlp.example/otlp", OtlpProtocol.HttpProtobuf, true)]
    [InlineData("https://user:password@otlp.example", OtlpProtocol.HttpProtobuf, false)]
    [InlineData("https://otlp.example/?token=value", OtlpProtocol.HttpProtobuf, false)]
    [InlineData("https://otlp.example/#part", OtlpProtocol.HttpProtobuf, false)]
    [InlineData("https://otlp.example/with space", OtlpProtocol.HttpProtobuf, false)]
    [InlineData("ftp://otlp.example", OtlpProtocol.HttpProtobuf, false)]
    [InlineData("otlp.example:4317", OtlpProtocol.Grpc, false)]
    [InlineData("/relative", OtlpProtocol.HttpProtobuf, false)]
    [InlineData("", OtlpProtocol.HttpProtobuf, false)]
    [InlineData(null, OtlpProtocol.HttpProtobuf, false)]
    public void Endpoint_rules(
        string? endpoint,
        OtlpProtocol protocol,
        bool valid) => Assert.Equal(valid, ExternalTelemetryRules.IsValidEndpoint(endpoint, protocol));

    [Theory]
    [InlineData("authorization", true)]
    [InlineData("DD-API-KEY", true)]
    [InlineData("Host", false)]
    [InlineData("content-type", false)]
    [InlineData("grpc-timeout", false)]
    [InlineData("two words", false)]
    [InlineData("line\r\nbreak", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Header_name_rules(string? name, bool valid) => Assert.Equal(
        valid,
        ExternalTelemetryRules.AreValidHeaderNames([name]));

    [Fact]
    public void Header_names_are_bounded_and_distinct_without_case()
    {
        Assert.False(ExternalTelemetryRules.AreValidHeaderNames(["x-key", "X-Key"]));
        Assert.True(ExternalTelemetryRules.AreValidHeaderNames(Enumerable.Range(0, 16).Select(index => $"x-{index}")));
        Assert.False(ExternalTelemetryRules.AreValidHeaderNames(Enumerable.Range(0, 17).Select(index => $"x-{index}")));
    }

    [Fact]
    public void Secret_headers_never_travel_without_TLS_and_the_scheme_matches_the_mode()
    {
        Assert.Throws<ArgumentException>(() => External(
            "http://otlp.example",
            [new("authorization", Token)],
            new InsecureTls()));
        Assert.Throws<ArgumentException>(() => External("http://otlp.example"));
        Assert.Throws<ArgumentException>(() => External("https://otlp.example", tls: new InsecureTls()));
        Assert.Equal("http://otlp.example", External("http://otlp.example", tls: new InsecureTls()).Endpoint);
    }

    [Theory]
    [InlineData("traces", true)]
    [InlineData("a", true)]
    [InlineData("Traces", false)]
    [InlineData("1traces", false)]
    [InlineData("traces-", false)]
    [InlineData("two words", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Name_rules(string? name, bool valid) =>
        Assert.Equal(valid, TelemetryDestinationFactory.IsValidName(name));

    [Fact]
    public void Event_round_trip_uses_a_named_change_and_carries_no_settings()
    {
        var changed = new TelemetryDestinationChangedEvent(
            "507f1f77bcf86cd799439012",
            "507f1f77bcf86cd799439013",
            2,
            TelemetryDestinationChange.SettingsChanged,
            EventCore.Create(TenantId));
        var json = JsonSerializer.Serialize(changed, EventExtensions.SerializerOptions);
        Assert.Contains("\"SettingsChanged\"", json);
        Assert.Equal(
            changed,
            JsonSerializer.Deserialize<TelemetryDestinationChangedEvent>(json, EventExtensions.SerializerOptions));
    }

    private static ExternalTelemetrySettings External(
        string? endpoint = null,
        TelemetryHeader[]? headers = null,
        TelemetryTls? tls = null) => ExternalTelemetrySettings.Create(
        endpoint ?? (tls is InsecureTls ? "http://otlp.example" : "https://otlp.example"),
        OtlpProtocol.Grpc,
        headers ?? [],
        tls ?? new SystemTrustTls());

    private static TelemetryDestination Create(TelemetryDestinationSettings settings) =>
        TelemetryDestinationFactory.Create(
            new TelemetryDestinationFactory.Placement(TenantId, "507f1f77bcf86cd799439013", "507f1f77bcf86cd799439014"),
            "traces",
            settings,
            new TelemetryDestinationFactory.CreateOptions("507f1f77bcf86cd799439012", CreatedAt));
}
