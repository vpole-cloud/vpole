// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Validation;

namespace Pole.Features.Telemetry.Application.Common;

public sealed record TelemetrySignalsDto(
    bool Logs,
    bool Metrics,
    bool Traces
);

/// <summary>The choice a request makes for one resource.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DestinationDeliveryInput), "Destination")]
[JsonDerivedType(typeof(OptedOutDeliveryInput), "OptedOut")]
public closed record TelemetryDeliveryInput;

public sealed record DestinationDeliveryInput(
    string DestinationId,
    TelemetrySignalsDto Signals
) : TelemetryDeliveryInput;

public sealed record OptedOutDeliveryInput : TelemetryDeliveryInput;

/// <summary>
///     A destination as the reader of a resource sees it. When the reader cannot see the destination's group, only
///     <see cref="Visible" /> is false and the ID and name are null.
/// </summary>
public sealed record TelemetryDestinationReferenceDto(
    bool Visible,
    string? Id,
    string? Name
);

/// <summary>What the resource chose for itself.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(DestinationDeliveryDto), "Destination")]
[JsonDerivedType(typeof(OptedOutDeliveryDto), "OptedOut")]
public closed record TelemetryDeliveryDto;

public sealed record DestinationDeliveryDto(
    TelemetryDestinationReferenceDto Destination,
    TelemetrySignalsDto Signals
) : TelemetryDeliveryDto;

public sealed record OptedOutDeliveryDto : TelemetryDeliveryDto;

/// <summary><see cref="GitOps" /> is set when a GitOps source manages the binding.</summary>
public sealed record TelemetryBindingDto(
    string Id,
    TelemetryDeliveryDto Delivery,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    GitResourceStatus? GitOps
);

public enum TelemetryDeliverySourceDto
{
    Resource,
    ResourceGroup,
}

/// <summary>Where the telemetry goes after the resource's choice and the group default are combined.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EffectiveDeliveredDto), "Delivered")]
[JsonDerivedType(typeof(EffectiveOptedOutDto), "OptedOut")]
[JsonDerivedType(typeof(EffectiveNotConfiguredDto), "NotConfigured")]
public closed record EffectiveTelemetryDto;

public sealed record EffectiveDeliveredDto(
    TelemetryDestinationReferenceDto Destination,
    TelemetrySignalsDto Signals,
    TelemetryDeliverySourceDto Source,
    TelemetryDeliveryStateDto Delivery
) : EffectiveTelemetryDto;

public sealed record EffectiveOptedOutDto : EffectiveTelemetryDto;

public sealed record EffectiveNotConfiguredDto : EffectiveTelemetryDto;

/// <summary><see cref="Binding" /> is null while the resource follows its group.</summary>
/// <param name="ResourceType">The type of the resource.</param>
/// <param name="ResourceId">The ID of the resource.</param>
/// <param name="Binding">The own choice of the resource, or null.</param>
/// <param name="Effective">What happens to the telemetry of the resource.</param>
/// <param name="DroppedWithoutHeader">
///     OTLP that did not arrive, because the application replaces the headers that vPole sets. Null when nothing was
///     dropped in the last hour.
/// </param>
/// <param name="CanSend">The signals that a resource of this type can send, whatever was chosen.</param>
public sealed record ResourceTelemetryDto(
    string ResourceType,
    string ResourceId,
    TelemetrySignalsDto CanSend,
    TelemetryBindingDto? Binding,
    EffectiveTelemetryDto Effective,
    TelemetryDropCounts? DroppedWithoutHeader
);

public sealed record TelemetryGroupDefaultDto(
    string Id,
    string ResourceGroupId,
    TelemetryDestinationReferenceDto Destination,
    TelemetrySignalsDto Signals,
    TelemetryDeliveryStateDto Delivery,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
);

public sealed class DestinationDeliveryInputValidator : AbstractValidator<DestinationDeliveryInput>
{
    public DestinationDeliveryInputValidator()
    {
        RuleFor(delivery => delivery.DestinationId).MongoObjectId("Destination ID");
        RuleFor(delivery => delivery.Signals)
            .Must(signals => signals is not null && signals.ToDomain().HasAny)
            .WithMessage("Select at least one of logs, metrics and traces.");
    }
}

internal static class TelemetryDeliveryMapping
{
    public static TelemetrySignals ToDomain(this TelemetrySignalsDto signals) =>
        new(signals.Logs, signals.Metrics, signals.Traces);

    public static TelemetrySignalsDto ToDto(this TelemetrySignals signals) =>
        new(signals.Logs, signals.Metrics, signals.Traces);

    public static DestinationDelivery ToDomain(this DestinationDeliveryInput delivery) =>
        DestinationDelivery.Create(delivery.DestinationId, delivery.Signals.ToDomain());

    public static TelemetryDelivery ToDomain(this TelemetryDeliveryInput delivery) => delivery switch
    {
        DestinationDeliveryInput destination => destination.ToDomain(),
        OptedOutDeliveryInput => new OptedOutDelivery(),
    };

    public static TelemetryDeliveryInput ToInput(this TelemetryDelivery delivery) => delivery switch
    {
        DestinationDelivery destination => new DestinationDeliveryInput(
            destination.DestinationId,
            destination.Signals.ToDto()),
        OptedOutDelivery => new OptedOutDeliveryInput(),
    };

    /// <summary>A choice that names a destination needs the permission to use it, in the destination's group.</summary>
    public static ResourceTarget UseTarget(this DestinationDeliveryInput delivery) =>
        ResourceTarget.Of<TelemetryDestination>(delivery.DestinationId, TelemetryPermissions.DestinationsUse);
}
