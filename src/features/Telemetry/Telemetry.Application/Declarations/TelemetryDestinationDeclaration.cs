// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Declarations;

internal enum TelemetryTlsModeDeclaration
{
    SystemTrust,
    CustomCa,
    Insecure,
}

internal sealed record TelemetrySecretKeyDeclaration(
    string Secret,
    string Key
);

internal sealed record TelemetryHeaderDeclaration(
    string Name,
    string Secret,
    string Key
);

internal sealed record TelemetryTlsDeclaration(
    [property: JsonConverter(typeof(TelemetryTlsModeConverter))]
    TelemetryTlsModeDeclaration Mode,
    TelemetrySecretKeyDeclaration? Certificate = null
);

internal sealed record ExternalTelemetryDeclaration(
    string Endpoint,
    [property: JsonConverter(typeof(OtlpProtocolConverter))]
    OtlpProtocol Protocol,
    IReadOnlyList<TelemetryHeaderDeclaration>? Headers = null,
    TelemetryTlsDeclaration? Tls = null
);

/// <summary>Each destination kind is one property; a manifest sets exactly one of them.</summary>
internal sealed record TelemetryDestinationDeclaration(
    string ResourceGroup,
    ExternalTelemetryDeclaration External,
    string? IsolationScope = null
)
{
    private const string EndpointField = "spec.external.endpoint";
    private const string HeadersField = "spec.external.headers";
    private const string TlsField = "spec.external.tls";
    private const string CertificateField = "spec.external.tls.certificate";

    public static TelemetryDestinationDeclaration Read(JsonElement spec) =>
        DeclarationJson.Read<TelemetryDestinationDeclaration>(spec);

    /// <summary>The accepted form: optional lists and the default TLS mode are written out.</summary>
    public static JsonElement NormalizeAndValidate(JsonElement spec)
    {
        var value = Read(spec);
        DeclarationJson.Require(DeclarationNames.Valid(value.ResourceGroup), DeclarationFieldPaths.ResourceGroup);
        DeclarationJson.Require(
            value.IsolationScope is null ||
            (value.IsolationScope != "default" && DeclarationNames.Valid(value.IsolationScope)),
            DeclarationFieldPaths.IsolationScope);
        DeclarationJson.Require(value.External is not null, "spec.external");

        var headers = value.External.Headers ?? [];
        var tls = value.External.Tls ?? new TelemetryTlsDeclaration(TelemetryTlsModeDeclaration.SystemTrust);
        DeclarationJson.Require(
            ExternalTelemetryRules.IsValidEndpoint(value.External.Endpoint, value.External.Protocol),
            EndpointField);
        DeclarationJson.Require(
            headers.All(header => header is not null && ValidKey(header.Secret, header.Key)) &&
            ExternalTelemetryRules.AreValidHeaderNames(headers.Select(header => header.Name)),
            HeadersField);
        DeclarationJson.Require(
            tls.Mode == TelemetryTlsModeDeclaration.CustomCa
                ? tls.Certificate is { } certificate && ValidKey(certificate.Secret, certificate.Key)
                : tls.Certificate is null,
            CertificateField);
        // The rules look only at the mode, so the Secret does not need an ID yet.
        var mode = ToDomain(tls, _ => new TelemetrySecretKey("", ""));
        DeclarationJson.Require(ExternalTelemetryRules.MatchesScheme(value.External.Endpoint, mode), TlsField);
        DeclarationJson.Require(ExternalTelemetryRules.AllowsHeaders(mode) || headers.Count == 0, HeadersField);
        return DeclarationJson.Write(value with { External = value.External with { Headers = headers, Tls = tls } });
    }

    public IEnumerable<DeclaredReference> References()
    {
        foreach (var header in External.Headers ?? [])
            yield return Reference(new TelemetrySecretKeyDeclaration(header.Secret, header.Key), HeadersField);
        if (External.Tls?.Certificate is { } certificate)
            yield return Reference(certificate, CertificateField);
        if (IsolationScope is not null)
            yield return new DeclaredReference(
                new ResourceAddress("IsolationScope", IsolationScope),
                DeclarationFieldPaths.IsolationScope);
    }

    /// <summary>The settings with Secret IDs in place of names.</summary>
    public TelemetryDestinationSettings ToSettings(IReadOnlyDictionary<string, string> secretIds)
    {
        return ExternalTelemetrySettings.Create(
            External.Endpoint,
            External.Protocol,
            (External.Headers ?? []).Select(header => new TelemetryHeader(
                header.Name,
                SecretKey(new TelemetrySecretKeyDeclaration(header.Secret, header.Key)))),
            External.Tls is null ? new SystemTrustTls() : ToDomain(External.Tls, SecretKey));

        TelemetrySecretKey SecretKey(TelemetrySecretKeyDeclaration key) =>
            TelemetrySecretKey.Create(secretIds[key.Secret], key.Key);
    }

    private static TelemetryTls ToDomain(
        TelemetryTlsDeclaration tls,
        Func<TelemetrySecretKeyDeclaration, TelemetrySecretKey> secretKey) => tls.Mode switch
    {
        TelemetryTlsModeDeclaration.SystemTrust => new SystemTrustTls(),
        TelemetryTlsModeDeclaration.CustomCa => new CustomCaTls(secretKey(tls.Certificate!)),
        TelemetryTlsModeDeclaration.Insecure => new InsecureTls(),
        _ => throw new ArgumentOutOfRangeException(nameof(tls)),
    };

    private static DeclaredReference Reference(TelemetrySecretKeyDeclaration key, string field) => new(
        new ResourceAddress("Secret", key.Secret),
        field,
        key.Key,
        RequiresAccess: true);

    private static bool ValidKey(string? secret, string? key) =>
        DeclarationNames.Valid(secret) && SecretKeyReferenceRules.ValidKey(key);
}

internal sealed class TelemetryTlsModeConverter()
    : JsonStringEnumConverter<TelemetryTlsModeDeclaration>(allowIntegerValues: false);

internal sealed class OtlpProtocolConverter() : JsonStringEnumConverter<OtlpProtocol>(allowIntegerValues: false);
