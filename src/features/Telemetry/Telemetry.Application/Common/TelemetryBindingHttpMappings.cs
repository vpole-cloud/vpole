// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Telemetry.Application.Bindings;

namespace Pole.Features.Telemetry.Application.Common;

public static class TelemetryBindingHttpMappings
{
    public static HttpProblem MapResourceUnsupported(TelemetryResourceUnsupported _) => Problem(
        422,
        "telemetry.resource-unsupported",
        "This resource type cannot send telemetry to a destination");

    public static HttpProblem MapResourceUnavailable(TelemetryResourceUnavailable _) => Problem(
        409,
        "telemetry.resource-unavailable",
        "The resource was deleted");

    public static HttpProblem MapBindingMissing(TelemetryBindingMissing _) => Problem(
        404,
        "telemetry.binding-not-found",
        "The resource has no telemetry binding");

    public static HttpProblem MapBindingRevisionConflict(TelemetryBindingRevisionConflict _) => Problem(
        409,
        "telemetry.binding-revision-conflict",
        "Telemetry binding changed");

    public static HttpProblem MapBindingGitOwned(TelemetryBindingGitOwned _) => Problem(
        409,
        "telemetry.git-owned",
        "Telemetry binding is managed by Git");

    public static HttpProblem MapGroupUnavailable(TelemetryGroupUnavailable _) => Problem(
        409,
        "telemetry.group-unavailable",
        "The resource group is being deleted");

    public static HttpProblem MapGroupDefaultMissing(TelemetryGroupDefaultMissing _) => Problem(
        404,
        "telemetry.group-default-not-found",
        "The resource group has no telemetry default");

    public static HttpProblem MapGroupDefaultRevisionConflict(TelemetryGroupDefaultRevisionConflict _) => Problem(
        409,
        "telemetry.group-default-revision-conflict",
        "Telemetry default changed");

    private static HttpProblem Problem(
        int status,
        string code,
        string title) => new(status, PoleProblemTypeId.FromCode(code), title, code);
}
