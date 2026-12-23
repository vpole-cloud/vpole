// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Common;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>A binding names a destination with its signals, or opts out of the group default.</summary>
internal sealed record TelemetryBindingDeclaration(
    ResourceAddress Service,
    string? Destination = null,
    TelemetrySignalsDto? Signals = null,
    bool OptOut = false
)
{
    public const string ServiceField = "spec.service";
    public const string DestinationField = "spec.destination";

    public static TelemetryBindingDeclaration Read(JsonElement spec) =>
        DeclarationJson.Read<TelemetryBindingDeclaration>(spec);

    public static JsonElement NormalizeAndValidate(JsonElement spec, BindableTelemetryResources bindable)
    {
        var value = Read(spec);
        DeclarationJson.Require(
            value.Service is not null && DeclarationNames.Valid(value.Service.Name) &&
            bindable.FindByKind(value.Service.Kind) is not null,
            ServiceField);
        DeclarationJson.Require(
            value.OptOut ? value.Destination is null : DeclarationNames.Valid(value.Destination),
            DestinationField);
        DeclarationJson.Require(
            value.OptOut ? value.Signals is null : value.Signals?.ToDomain().HasAny == true,
            "spec.signals");
        return DeclarationJson.Write(value);
    }

    public ResourceAddress? DestinationAddress =>
        Destination is null ? null : new ResourceAddress(TelemetryDeclarationKinds.Destination, Destination);
}
