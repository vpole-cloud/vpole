// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>The resources whose signal goes to a destination. A resource may send each signal to it or not.</summary>
public sealed record TelemetryExporterResources(
    ImmutableArray<string> Logs,
    ImmutableArray<string> Metrics,
    ImmutableArray<string> Traces
);

/// <summary>
///     The groups whose default is a destination, for each signal. The exporter also sends it data of resources that it does
///     not know, so a new resource loses nothing.
/// </summary>
/// <param name="TenantId">The tenant of the destination. Only its data can match.</param>
/// <param name="Logs">IDs of the groups that send their logs.</param>
/// <param name="Metrics">IDs of the groups that send their metrics.</param>
/// <param name="Traces">IDs of the groups that send their traces.</param>
public sealed record TelemetryExporterGroups(
    string TenantId,
    ImmutableArray<string> Logs,
    ImmutableArray<string> Metrics,
    ImmutableArray<string> Traces
);

/// <summary>One destination of any tenant, with everything that the exporter needs to send data there.</summary>
/// <param name="DestinationId">ID of the destination.</param>
/// <param name="Connection">Where and how data is sent.</param>
/// <param name="Credentials">
///     Null while they cannot be decrypted. The exporter then keeps the settings that it already has.
/// </param>
/// <param name="Resources">Resources that have chosen the destination themselves.</param>
/// <param name="Groups">Null when no group uses the destination.</param>
/// <param name="InUse">
///     False when no resource sends to the destination yet. It then gets queues only while there is room for everybody.
/// </param>
public sealed record TelemetryExporterDestination(
    string DestinationId,
    ExternalTelemetryConnection Connection,
    TelemetryDestinationCredentials? Credentials,
    TelemetryExporterResources Resources,
    TelemetryExporterGroups? Groups = null,
    bool InUse = true
)
{
    public bool SendsLogs => !Resources.Logs.IsEmpty || Groups is { Logs.IsEmpty: false };
    public bool SendsMetrics => !Resources.Metrics.IsEmpty || Groups is { Metrics.IsEmpty: false };
    public bool SendsTraces => !Resources.Traces.IsEmpty || Groups is { Traces.IsEmpty: false };

    /// <summary>One for each signal.</summary>
    public int Queues => Convert.ToInt32(SendsLogs) + Convert.ToInt32(SendsMetrics) + Convert.ToInt32(SendsTraces);
}

/// <summary>One exporter of the collector, without its queue.</summary>
public sealed record TelemetryExporterEntry(
    string Type,
    JsonObject Settings
)
{
    /// <summary>Equal for equal settings. It depends on credentials, so it belongs only next to them.</summary>
    public string Fingerprint() => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{Type} {Settings.ToJsonString()}")));

    /// <summary>Null for an entry without a valid endpoint.</summary>
    public Uri? Endpoint() => Settings["endpoint"]?.GetValue<string>() is { } endpoint && Uri.TryCreate(
        endpoint.Replace("$$", "$", StringComparison.Ordinal),
        UriKind.Absolute,
        out var uri)
        ? uri
        : null;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Type = {Type}, Settings = [redacted]");
        return true;
    }
}

/// <param name="Entries">
///     What the exporter uses now, by destination, for destinations that have not changed since. Their old credentials
///     may stay while the new ones cannot be decrypted.
/// </param>
/// <param name="LeftOut">Fingerprints of entries that stopped the exporter, by destination.</param>
public sealed record TelemetryExporterHistory(
    IReadOnlyDictionary<string, TelemetryExporterEntry> Entries,
    IReadOnlyDictionary<string, string> LeftOut
)
{
    public static TelemetryExporterHistory None { get; } = new(
        new Dictionary<string, TelemetryExporterEntry>(),
        new Dictionary<string, string>());
}

public sealed record RejectedTelemetryDestination(
    string DestinationId,
    TelemetryDestinationProblem Problem
);

/// <summary>
///     Checks values that come from the Secrets of tenants. The exporter serves every tenant and does not start with a
///     configuration that it cannot read, so one unusable value must cost only its own destination.
/// </summary>
internal static class TelemetryCredentialRules
{
    public const int MaximumHeaderCharacters = 16 * 1024;
    public const int MaximumCertificateAuthorityCharacters = 64 * 1024;

    private const int MaximumSerialNumberBytes = 20;
    private const string RsaOid = "1.2.840.113549.1.1.1";
    private const string EllipticCurveOid = "1.2.840.10045.2.1";

    // NIST P-256, P-384 and P-521. Their names differ between platforms.
    private static readonly string[] Curves = ["1.2.840.10045.3.1.7", "1.3.132.0.34", "1.3.132.0.35"];

    public static TelemetryDestinationProblem? CheckHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Values.Any(value => value.AsSpan().ContainsAnyExceptInRange(' ', '~')))
            return TelemetryDestinationProblem.HeaderValue;
        return headers.Sum(header => header.Key.Length + header.Value.Length) > MaximumHeaderCharacters
            ? TelemetryDestinationProblem.HeadersTooLarge
            : null;
    }

    /// <summary>
    ///     The certificates that the exporter reads for sure, written again as PEM, or null without any. The exporter is
    ///     stricter than .NET, and refuses to start when it can read none of them.
    /// </summary>
    public static string? NormalizeCertificateAuthority(string? pem)
    {
        if (pem is null || pem.Length > MaximumCertificateAuthorityCharacters)
            return null;
        var certificates = new X509Certificate2Collection();
        try
        {
            certificates.ImportFromPem(pem);
            var usable = certificates.Where(IsUsable)
                .Select(certificate => certificate.ExportCertificatePem())
                .ToArray();
            return usable.Length == 0 ? null : string.Join('\n', usable);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            foreach (var certificate in certificates)
                certificate.Dispose();
        }
    }

    private static bool IsUsable(X509Certificate2 certificate)
    {
        var serial = certificate.SerialNumberBytes.Span;
        if (certificate.Version != 3 || serial.Length is 0 or > MaximumSerialNumberBytes || (serial[0] & 0x80) != 0)
            return false;
        switch (certificate.PublicKey.Oid.Value)
        {
            case RsaOid:
                using (var rsa = certificate.GetRSAPublicKey())
                    return rsa is not null;
            case EllipticCurveOid:
                using (var key = certificate.GetECDsaPublicKey())
                    return key is not null && Curves.Contains(
                        key.ExportParameters(false).Curve.Oid.Value,
                        StringComparer.Ordinal);
            default:
                return false;
        }
    }
}
