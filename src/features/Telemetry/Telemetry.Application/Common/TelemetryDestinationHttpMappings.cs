// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Telemetry.Application.Destinations;

namespace Pole.Features.Telemetry.Application.Common;

public static class TelemetryDestinationHttpMappings
{
    /// <summary>The same code and title the Mediator returns for a destination outside the caller's read scope.</summary>
    public static HttpProblem MapDestinationMissing(TelemetryDestinationMissing _) => Problem(
        404,
        TelemetryDestinationGroupLocator.NotFound.Code,
        TelemetryDestinationGroupLocator.NotFound.Title);

    public static HttpProblem MapDestinationNameExists(TelemetryDestinationNameAlreadyExists _) => Problem(
        409,
        "telemetry.destination-name-exists",
        "A telemetry destination with this name exists");

    public static HttpProblem MapDestinationRevisionConflict(TelemetryDestinationRevisionConflict _) => Problem(
        409,
        "telemetry.destination-revision-conflict",
        "Telemetry destination changed");

    public static HttpProblem MapDestinationGitOwned(TelemetryDestinationGitOwned _) => Problem(
        409,
        "telemetry.git-owned",
        "Telemetry destination is managed by Git");

    public static HttpProblem MapDestinationInUse(TelemetryDestinationInUse _) => Problem(
        409,
        "telemetry.destination-in-use",
        "A binding or a group default uses this telemetry destination");

    public static HttpProblem MapDestinationRegistrationConflict(TelemetryDestinationRegistrationConflict _) => Problem(
        409,
        "telemetry.destination-registration-conflict",
        "Telemetry destination registration changed");

    public static HttpProblem MapDestinationScopeUnavailable(TelemetryDestinationScopeUnavailable _) => Problem(
        422,
        "telemetry.destination-scope-unavailable",
        "Telemetry destination scope is unavailable");

    public static HttpProblem MapDestinationSecretAccessDenied(TelemetryDestinationSecretAccessDenied _) => Problem(
        422,
        "telemetry.destination-secret-unavailable",
        "Access to the selected Secret keys is unavailable");

    private static HttpProblem Problem(
        int status,
        string code,
        string title) => new(status, PoleProblemTypeId.FromCode(code), title, code);
}
