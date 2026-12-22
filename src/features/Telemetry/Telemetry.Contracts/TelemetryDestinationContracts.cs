// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text;

namespace Pole.Features.Telemetry.Contracts;

public sealed record TelemetryDestinationReference(
    string TenantId,
    string DestinationId
);

public enum TelemetryDestinationProtocol
{
    Grpc,
    HttpProtobuf,
}

public enum TelemetryDestinationTlsMode
{
    SystemTrust,
    CustomCa,
    Insecure,
}

/// <summary>How to reach a destination, without credentials. Each destination kind is one case.</summary>
public closed record TelemetryDestinationConnection;

public sealed record ExternalTelemetryConnection(
    string Endpoint,
    TelemetryDestinationProtocol Protocol,
    TelemetryDestinationTlsMode TlsMode,
    ImmutableArray<string> HeaderNames
) : TelemetryDestinationConnection;

public sealed record TelemetryDestinationDescription(
    string DestinationId,
    string ResourceGroupId,
    long Revision,
    TelemetryDestinationConnection Connection
);

/// <summary>The destination's current settings, or null when it does not exist. It does no authorization.</summary>
public delegate Task<TelemetryDestinationDescription?> LoadTelemetryDestination(
    TelemetryDestinationReference reference,
    CancellationToken cancellationToken = default);

/// <summary>
///     The current header values by header name, and the PEM certificate authority of a <c>CustomCa</c> destination.
///     They belong to the settings of <see cref="Revision" />. Never log, store or publish the values.
/// </summary>
public sealed record TelemetryDestinationCredentials(
    long Revision,
    ImmutableDictionary<string, string> Headers,
    string? CertificateAuthority
)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Revision = {Revision}, Headers = [redacted], CertificateAuthority = [redacted]");
        return true;
    }
}

public sealed record TelemetryDestinationNotFound;

/// <summary>
///     The destination may not read a referenced Secret key, for example because its grant was detached. Stop using
///     credentials read before; a <c>CredentialsChanged</c> event follows when the grant is restored.
/// </summary>
public sealed record TelemetryDestinationCredentialsDenied;

/// <summary>The Secret encryption service is unavailable. Retry; credentials read before may be kept until then.</summary>
public sealed record TelemetryDestinationCredentialsUnavailable;

public union ReadTelemetryDestinationCredentialsOutcome(
    TelemetryDestinationCredentials,
    TelemetryDestinationNotFound,
    TelemetryDestinationCredentialsDenied,
    TelemetryDestinationCredentialsUnavailable);

/// <summary>Decrypts the destination's credentials for the control plane. It does no authorization.</summary>
public delegate Task<ReadTelemetryDestinationCredentialsOutcome> ReadTelemetryDestinationCredentials(
    TelemetryDestinationReference reference,
    CancellationToken cancellationToken = default);
