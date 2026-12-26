// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.Events.Abstractions;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryBindingTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string GroupId = "507f1f77bcf86cd799439013";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DestinationDelivery Own = Delivery("507f1f77bcf86cd799439021");
    private static readonly DestinationDelivery Default = Delivery("507f1f77bcf86cd799439022");

    [Fact]
    public void The_resources_own_choice_wins_over_the_group_default()
    {
        Assert.Equal(new EffectiveDelivery(Own, false), EffectiveTelemetry.Resolve(Own, Default));
        Assert.Equal(new EffectiveDelivery(Own, false), EffectiveTelemetry.Resolve(Own, null));
        Assert.Equal(new EffectiveOptOut(), EffectiveTelemetry.Resolve(new OptedOutDelivery(), Default));
        Assert.Equal(new EffectiveOptOut(), EffectiveTelemetry.Resolve(new OptedOutDelivery(), null));
        Assert.Equal(new EffectiveDelivery(Default, true), EffectiveTelemetry.Resolve(null, Default));
        Assert.Equal(new EffectiveNotConfigured(), EffectiveTelemetry.Resolve(null, null));
    }

    [Fact]
    public void A_delivery_needs_a_signal()
    {
        Assert.Throws<ArgumentException>(() => DestinationDelivery.Create(
            Own.DestinationId,
            new TelemetrySignals(false, false, false)));
        Assert.True(new TelemetrySignals(false, false, true).HasAny);
    }

    [Fact]
    public void BSON_preserves_both_binding_choices_and_the_group_default()
    {
        TelemetryDelivery[] choices = [Own, new OptedOutDelivery()];
        foreach (var binding in choices.Select(Binding))
        {
            var bson = binding.ToBsonDocument();
            Assert.False(bson["Delivery"].AsBsonDocument.Contains("HasAny"));
            Assert.Equal(binding, BsonSerializer.Deserialize<TelemetryBinding>(bson));
        }

        var groupDefault = TelemetryBindingFactory.CreateGroupDefault(
            TenantId,
            GroupId,
            Default,
            new TelemetryBindingFactory.CreateOptions("507f1f77bcf86cd799439031", CreatedAt));
        Assert.Equal(groupDefault, BsonSerializer.Deserialize<TelemetryGroupDefault>(groupDefault.ToBsonDocument()));
    }

    [Fact]
    public void Only_a_different_choice_advances_the_revision()
    {
        var binding = Binding(Own);
        Assert.Same(binding, binding.ChangeDelivery(Delivery(Own.DestinationId), CreatedAt.AddHours(1)));
        var changed = binding.ChangeDelivery(new OptedOutDelivery(), CreatedAt.AddHours(1));
        Assert.Equal(2, changed.Revision);
        Assert.Equal(CreatedAt.AddHours(1), changed.Timestamps.UpdatedAtUtc);
    }

    [Fact]
    public void Events_round_trip_with_their_scope()
    {
        EffectiveTelemetryScope[] scopes =
        [
            new ResourceTelemetryScope("pole/web-service", "507f1f77bcf86cd799439041"),
            new ResourceGroupTelemetryScope()
        ];
        foreach (var scope in scopes)
        {
            var changed = new EffectiveTelemetryDestinationChangedEvent(GroupId, scope, EventCore.Create(TenantId));
            var json = JsonSerializer.Serialize(changed, EventExtensions.SerializerOptions);
            Assert.Equal(
                changed,
                JsonSerializer.Deserialize<EffectiveTelemetryDestinationChangedEvent>(
                    json,
                    EventExtensions.SerializerOptions));
        }
    }

    [Fact]
    public void Credentials_never_print_their_values()
    {
        var credentials = new TelemetryDestinationCredentials(
            3,
            ImmutableDictionary<string, string>.Empty.Add("authorization", "private-token"),
            "private-certificate");
        Assert.DoesNotContain("private-", credentials.ToString());
        Assert.Contains("Revision = 3", credentials.ToString());
    }

    private static DestinationDelivery Delivery(string destinationId) => DestinationDelivery.Create(
        destinationId,
        new TelemetrySignals(true, false, true));

    private static TelemetryBinding Binding(TelemetryDelivery delivery) => TelemetryBindingFactory.Create(
        new TelemetryBindingFactory.Resource(TenantId, GroupId, "pole/web-service", "507f1f77bcf86cd799439041"),
        delivery,
        null,
        new TelemetryBindingFactory.CreateOptions("507f1f77bcf86cd799439030", CreatedAt));
}
