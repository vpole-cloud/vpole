// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Telemetry.Application;

public static class TelemetryPermissions
{
    public const string Namespace = "pole/telemetry";

    public const string DestinationsRead = Namespace + ".destinations.read";

    /// <summary>Create destinations and change their settings.</summary>
    public const string DestinationsWrite = Namespace + ".destinations.write";

    public const string DestinationsDelete = Namespace + ".destinations.delete";

    /// <summary>Send the telemetry of resources, also of other groups, to the group's destinations.</summary>
    public const string DestinationsUse = Namespace + ".destinations.use";

    public const string BindingsRead = Namespace + ".bindings.read";

    /// <summary>Choose where the group's resources send telemetry, one by one or with the group default.</summary>
    public const string BindingsWrite = Namespace + ".bindings.write";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(DestinationsRead, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(DestinationsWrite, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(DestinationsDelete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(DestinationsUse, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(BindingsRead, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(BindingsWrite, TenantPermissionScope.ResourceGroup, TenantRole.Member),
        ]);
}
