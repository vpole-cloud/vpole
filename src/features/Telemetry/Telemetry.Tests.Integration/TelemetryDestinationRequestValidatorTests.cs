// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Endpoints;
using Pole.Features.Telemetry.Domain;
using Xunit;

namespace Pole.Features.Telemetry.Tests.Integration;

public sealed class TelemetryDestinationRequestValidatorTests
{
    private const string Id = "6864f0f0f0f0f0f0f0f0f0f0";
    private static readonly TelemetrySecretKeyDto NoSecret = new("", "");

    // The console finds the field of a refusal by these paths (modules/telemetry/refusals.ts).
    [Theory]
    [InlineData("Endpoint")]
    [InlineData("Headers")]
    [InlineData("tls.certificate")]
    public void A_refusal_names_the_setting_that_it_is_about(string setting)
    {
        var settings = new ExternalTelemetrySettingsDto(
            "https://otlp.example.net",
            OtlpProtocol.HttpProtobuf,
            [],
            new SystemTrustTlsDto());
        settings = setting switch
        {
            "Endpoint" => settings with { Endpoint = "https://otlp.example.net?token=1" },
            "Headers" => settings with { Headers = [new TelemetryHeaderDto("Authorization", NoSecret)] },
            _ => settings with { Tls = new CustomCaTlsDto(NoSecret) },
        };

        var created = new CreateTelemetryDestinationValidator().Validate(
            new CreateTelemetryDestinationRequest(
                "alpha",
                new CreateTelemetryDestinationBody("main-otlp", Id, Id, settings)));
        var updated = new UpdateTelemetryDestinationValidator().Validate(
            new UpdateTelemetryDestinationRequest("alpha", Id, new UpdateTelemetryDestinationBody(1, settings)));

        var path = $"Body.Settings.external.{setting}";
        Assert.Equal(path, Assert.Single(created.Errors).PropertyName);
        Assert.Equal(path, Assert.Single(updated.Errors).PropertyName);
    }
}
