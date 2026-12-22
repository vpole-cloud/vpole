// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Validation;

namespace Pole.Features.Telemetry.Application.Common;

/// <summary>The settings of one destination kind, in requests and responses. They reference Secrets, never values.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExternalTelemetrySettingsDto), "External")]
public closed record TelemetryDestinationSettingsDto;

public sealed record ExternalTelemetrySettingsDto(
    string Endpoint,
    OtlpProtocol Protocol,
    IReadOnlyList<TelemetryHeaderDto> Headers,
    TelemetryTlsDto Tls
) : TelemetryDestinationSettingsDto;

public sealed record TelemetryHeaderDto(
    string Name,
    TelemetrySecretKeyDto Value
);

public sealed record TelemetrySecretKeyDto(
    string SecretId,
    string Key
);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "mode")]
[JsonDerivedType(typeof(SystemTrustTlsDto), "SystemTrust")]
[JsonDerivedType(typeof(CustomCaTlsDto), "CustomCa")]
[JsonDerivedType(typeof(InsecureTlsDto), "Insecure")]
public closed record TelemetryTlsDto;

public sealed record SystemTrustTlsDto : TelemetryTlsDto;

public sealed record CustomCaTlsDto(
    TelemetrySecretKeyDto Certificate
) : TelemetryTlsDto;

public sealed record InsecureTlsDto : TelemetryTlsDto;

public sealed class TelemetryDestinationSettingsValidator : AbstractValidator<TelemetryDestinationSettingsDto>
{
    public TelemetryDestinationSettingsValidator() => RuleFor(settings => settings as ExternalTelemetrySettingsDto)
        .SetValidator(new ExternalTelemetrySettingsValidator()!)
        .When(settings => settings is ExternalTelemetrySettingsDto)
        .OverridePropertyName("external");
}

public sealed class ExternalTelemetrySettingsValidator : AbstractValidator<ExternalTelemetrySettingsDto>
{
    public ExternalTelemetrySettingsValidator()
    {
        RuleFor(settings => settings.Protocol).IsInEnum();
        RuleFor(settings => settings.Endpoint)
            .Must((settings, endpoint) => ExternalTelemetryRules.IsValidEndpoint(endpoint, settings.Protocol))
            .WithMessage(
                "Use an absolute HTTP(S) URL without credentials, query or fragment. A gRPC endpoint has no path.");
        RuleFor(settings => settings.Tls).NotNull();
        RuleFor(settings => settings.Tls)
            .Must((settings, tls) => ExternalTelemetryRules.MatchesScheme(settings.Endpoint, tls.ToDomain()))
            .When(settings => IsComplete(settings.Tls))
            .WithMessage("Use https with a TLS mode, or http with the Insecure mode.");
        RuleFor(settings => (settings.Tls as CustomCaTlsDto)!.Certificate)
            .Must(IsComplete)
            .When(settings => settings.Tls is CustomCaTlsDto)
            .OverridePropertyName("tls.certificate")
            .WithMessage(SecretKeyMessage);

        RuleFor(settings => settings.Headers).NotNull();
        When(
            settings => settings.Headers is not null,
            () =>
            {
                RuleFor(settings => settings.Headers)
                    .Must(headers => headers.All(header => IsComplete(header?.Value)))
                    .WithMessage(SecretKeyMessage);
                RuleFor(settings => settings.Headers)
                    .Must(headers => ExternalTelemetryRules.AreValidHeaderNames(headers.Select(header => header?.Name)))
                    .WithMessage(
                        $"Use at most {ExternalTelemetryRules.MaximumHeaders} distinct header names that the exporter does not reserve.");
                RuleFor(settings => settings.Headers)
                    .Empty()
                    .When(
                        settings => settings.Tls is InsecureTlsDto,
                        ApplyConditionTo.CurrentValidator)
                    .WithMessage("Headers from a Secret require TLS.");
            });
    }

    private const string SecretKeyMessage = "Select an existing Secret by ID and a valid key name.";

    private static bool IsComplete(TelemetryTlsDto? tls) => tls switch
    {
        null => false,
        CustomCaTlsDto custom => IsComplete(custom.Certificate),
        SystemTrustTlsDto or InsecureTlsDto => true,
    };

    private static bool IsComplete(TelemetrySecretKeyDto? key) => key is not null &&
        MongoDB.Bson.ObjectId.TryParse(key.SecretId, out _) && SecretKeyReferenceRules.ValidKey(key.Key);
}

internal static class TelemetryDestinationSettingsMapping
{
    public static TelemetryDestinationSettings ToDomain(this TelemetryDestinationSettingsDto settings) =>
        settings switch
        {
            ExternalTelemetrySettingsDto external => ExternalTelemetrySettings.Create(
                external.Endpoint,
                external.Protocol,
                external.Headers.Select(header => new TelemetryHeader(header.Name, header.Value.ToDomain())),
                external.Tls.ToDomain()),
        };

    public static TelemetryTls ToDomain(this TelemetryTlsDto tls) => tls switch
    {
        SystemTrustTlsDto => new SystemTrustTls(),
        CustomCaTlsDto custom => new CustomCaTls(custom.Certificate.ToDomain()),
        InsecureTlsDto => new InsecureTls(),
    };

    public static TelemetryDestinationSettingsDto ToDto(this TelemetryDestinationSettings settings) => settings switch
    {
        ExternalTelemetrySettings external => new ExternalTelemetrySettingsDto(
            external.Endpoint,
            external.Protocol,
            external.Headers.Select(header => new TelemetryHeaderDto(header.Name, header.Value.ToDto())).ToArray(),
            external.Tls switch
            {
                SystemTrustTls => new SystemTrustTlsDto(),
                CustomCaTls custom => new CustomCaTlsDto(custom.Certificate.ToDto()),
                InsecureTls => new InsecureTlsDto(),
            }),
    };

    /// <summary>
    ///     The Secrets the settings read, each once. Granting their keys writes the Secrets, and a changed endpoint
    ///     receives their values, so both creating and changing a destination need write access to them.
    /// </summary>
    public static IEnumerable<ResourceTarget> SecretTargets(this TelemetryDestinationSettingsDto settings) => settings
        .ToDomain()
        .SecretKeys
        .Select(key => key.SecretId)
        .Distinct(StringComparer.Ordinal)
        .Select(secretId => ResourceTarget.KnownNamed(SecretResourceType.Id.Value, secretId, ResourceAccess.Write));

    private static TelemetrySecretKey ToDomain(this TelemetrySecretKeyDto key) =>
        TelemetrySecretKey.Create(key.SecretId, key.Key);

    private static TelemetrySecretKeyDto ToDto(this TelemetrySecretKey key) => new(key.SecretId, key.Key);
}
