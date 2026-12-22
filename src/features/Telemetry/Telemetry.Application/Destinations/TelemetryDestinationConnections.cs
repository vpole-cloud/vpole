// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>What the exporter needs of a destination: its connection, and separately its credentials.</summary>
public sealed class TelemetryDestinationConnections(
    TelemetryDestinationReads reads,
    ReadConsumerSecretValues readSecret
)
{
    /// <summary>The <see cref="LoadTelemetryDestination" /> contract.</summary>
    public async Task<TelemetryDestinationDescription?> DescribeAsync(
        TelemetryDestinationReference reference,
        CancellationToken ct) =>
        await reads.LoadAsync(reference.TenantId, reference.DestinationId, ct) is { } destination
            ? new TelemetryDestinationDescription(
                destination.Id,
                destination.ResourceGroupId,
                destination.Revision,
                Connection(destination.Settings))
            : null;

    /// <summary>The <see cref="ReadTelemetryDestinationCredentials" /> contract.</summary>
    public async Task<ReadTelemetryDestinationCredentialsOutcome> ReadCredentialsAsync(
        TelemetryDestinationReference reference,
        CancellationToken ct)
    {
        if (await reads.LoadAsync(reference.TenantId, reference.DestinationId, ct) is not { } destination)
            return new TelemetryDestinationNotFound();

        var values = new Dictionary<TelemetrySecretKey, string>();
        foreach (var keys in destination.Settings.SecretKeys.GroupBy(key => key.SecretId, StringComparer.Ordinal))
        {
            var outcome = await readSecret(
                new ConsumerSecretAccessRequest(
                    destination.TenantId,
                    destination.ResourceGroupId,
                    destination.IsolationScopeId,
                    TelemetryResourceTypes.Destination,
                    destination.Id,
                    keys.Key,
                    [.. keys.Select(key => key.Key)]),
                ct);
            switch (outcome)
            {
                case ConsumerSecretValues secret:
                    foreach (var key in keys)
                        values.Add(key, secret.Values[key.Key]);
                    break;
                case ConsumerSecretAccessDenied:
                    return new TelemetryDestinationCredentialsDenied();
                case ManagedSecretEncryptionUnavailable:
                    return new TelemetryDestinationCredentialsUnavailable();
            }
        }

        return destination.Settings switch
        {
            ExternalTelemetrySettings external => new TelemetryDestinationCredentials(
                destination.Revision,
                external.Headers.ToImmutableDictionary(
                    header => header.Name,
                    header => values[header.Value],
                    StringComparer.OrdinalIgnoreCase),
                external.Tls is CustomCaTls custom ? values[custom.Certificate] : null),
        };
    }

    private static TelemetryDestinationConnection Connection(TelemetryDestinationSettings settings) => settings switch
    {
        ExternalTelemetrySettings external => new ExternalTelemetryConnection(
            external.Endpoint,
            external.Protocol switch
            {
                OtlpProtocol.Grpc => TelemetryDestinationProtocol.Grpc,
                OtlpProtocol.HttpProtobuf => TelemetryDestinationProtocol.HttpProtobuf,
                _ => throw new InvalidOperationException("Unsupported OTLP protocol."),
            },
            external.Tls switch
            {
                SystemTrustTls => TelemetryDestinationTlsMode.SystemTrust,
                CustomCaTls => TelemetryDestinationTlsMode.CustomCa,
                InsecureTls => TelemetryDestinationTlsMode.Insecure,
            },
            [.. external.Headers.Select(header => header.Name)]),
    };
}
