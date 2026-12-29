// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     The versions of the choice of a resource and of the default of a group. "Nothing chosen yet" has a version too, so
///     that of two first choices only one wins: the ID of the resource or group with revision 0. A stored choice has its
///     own ID and starts at revision 1.
/// </summary>
internal static class TelemetryChoiceVersions
{
    public static ResourceVersion NothingChosen(string resourceOrGroupId) => new(resourceOrGroupId, 0);

    public static ResourceVersion Of(TelemetryBinding? binding, string resourceId) => binding is null
        ? NothingChosen(resourceId)
        : new ResourceVersion(binding.Id, binding.Revision);

    public static ResourceVersion Of(TelemetryGroupDefault? groupDefault, string resourceGroupId) =>
        groupDefault is null
            ? NothingChosen(resourceGroupId)
            : new ResourceVersion(groupDefault.Id, groupDefault.Revision);

    public static ResourceVersion Version(this ResourceTelemetryDto telemetry) => telemetry.Binding is { } binding
        ? new ResourceVersion(binding.Id, binding.Revision)
        : NothingChosen(telemetry.ResourceId);

    public static ResourceVersion Version(this TelemetryGroupDefaultDto groupDefault) =>
        new(groupDefault.Id, groupDefault.Revision);
}
