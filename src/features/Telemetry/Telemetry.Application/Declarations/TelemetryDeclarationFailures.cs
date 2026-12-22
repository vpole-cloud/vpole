// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Telemetry.Application.Declarations;

internal closed record TelemetryDeclarationFailure : IDeclarationFailure
{
    /// <summary>The stable code a run shows for the failure.</summary>
    public static string Describe(IDeclarationFailure failure) => failure is TelemetryDeclarationFailure declared
        ? declared switch
        {
            TelemetryDeclarationScopeUnavailable => "telemetry-scope-unavailable",
            TelemetryDeclarationSecretAccessUnavailable => "telemetry-secret-access-unavailable",
            TelemetryDeclarationSecretValuesMissing => "telemetry-secret-values-missing",
            TelemetryDeclarationDestinationNameExists => "telemetry-destination-name-exists",
            TelemetryDeclarationRegistrationConflict => "telemetry-registration-conflict",
            TelemetryDeclarationDestinationInUse => "telemetry-destination-in-use",
            TelemetryDeclarationDestinationUnavailable => "telemetry-destination-unavailable",
            TelemetryDeclarationServiceUnavailable => "telemetry-service-unavailable",
            TelemetryDeclarationBindingExists => "telemetry-binding-exists",
        }
        : throw new ArgumentException("The failure belongs to another declaration provider.", nameof(failure));
}

internal sealed record TelemetryDeclarationScopeUnavailable : TelemetryDeclarationFailure;

/// <summary>No <c>SecretBinding</c> gives the destination a Secret key that its settings name.</summary>
internal sealed record TelemetryDeclarationSecretAccessUnavailable : TelemetryDeclarationFailure;

/// <summary>The Secret exists without a value for a key; supplying it lets the declaration continue.</summary>
internal sealed record TelemetryDeclarationSecretValuesMissing : TelemetryDeclarationFailure;

internal sealed record TelemetryDeclarationDestinationNameExists : TelemetryDeclarationFailure;

internal sealed record TelemetryDeclarationRegistrationConflict : TelemetryDeclarationFailure;

internal sealed record TelemetryDeclarationDestinationInUse : TelemetryDeclarationFailure;

internal sealed record TelemetryDeclarationDestinationUnavailable : TelemetryDeclarationFailure;

internal sealed record TelemetryDeclarationServiceUnavailable : TelemetryDeclarationFailure;

/// <summary>The service already has a binding that this declaration did not create.</summary>
internal sealed record TelemetryDeclarationBindingExists : TelemetryDeclarationFailure;
