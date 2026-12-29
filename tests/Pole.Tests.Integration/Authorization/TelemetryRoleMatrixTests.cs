// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class TelemetryRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    private const string Route = "/api/v1/telemetry/destinations";
    private const string DestinationPlaceholder = "{destination}";
    private const string GroupPlaceholder = "{group}";
    private const string ServicePlaceholder = "{service}";

    private const string BindingRoute
        = $"/api/v1/telemetry/bindings?resourceType=pole%2Fweb-service&resourceId={ServicePlaceholder}";

    private const string DefaultRoute = $"/api/v1/telemetry/group-defaults/{GroupPlaceholder}";

    private static readonly object Settings = new
    {
        kind = "External",
        endpoint = "https://otlp.example.test",
        protocol = "Grpc",
        headers = Array.Empty<object>(),
        tls = new { mode = "SystemTrust" },
    };

    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list destinations",
                "GET",
                Route,
                TelemetryPermissions.DestinationsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "read destination",
                "GET",
                $"{Route}/{DestinationPlaceholder}",
                TelemetryPermissions.DestinationsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "read users of destination",
                "GET",
                $"{Route}/{DestinationPlaceholder}/users",
                TelemetryPermissions.DestinationsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "create destination",
                "POST",
                Route,
                TelemetryPermissions.DestinationsWrite,
                TenantRole.Member,
                new
                {
                    name = "role-matrix",
                    resourceGroupId = ObjectId.GenerateNewId().ToString(),
                    isolationScopeId = ObjectId.GenerateNewId().ToString(),
                    settings = Settings,
                }),
            new GuardedAction(
                "update destination",
                "PUT",
                $"{Route}/{DestinationPlaceholder}",
                TelemetryPermissions.DestinationsWrite,
                TenantRole.Member,
                new { expectedRevision = 999, settings = Settings }),
            new GuardedAction(
                "delete destination",
                "DELETE",
                $"{Route}/{DestinationPlaceholder}?expectedRevision=999",
                TelemetryPermissions.DestinationsDelete,
                TenantRole.Member),
            new GuardedAction(
                "read binding",
                "GET",
                BindingRoute,
                TelemetryPermissions.BindingsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "remove binding",
                "DELETE",
                $"{BindingRoute}&expectedRevision=999",
                TelemetryPermissions.BindingsWrite,
                TenantRole.Member),
            new GuardedAction(
                "read group default",
                "GET",
                DefaultRoute,
                TelemetryPermissions.BindingsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "read services of group",
                "GET",
                $"{DefaultRoute}/services",
                TelemetryPermissions.BindingsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "remove group default",
                "DELETE",
                $"{DefaultRoute}?expectedRevision=999",
                TelemetryPermissions.BindingsWrite,
                TenantRole.Member),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        if (!action.Route.Contains('{', StringComparison.Ordinal))
            return action;
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var destination = await Fixture.DbContext.InsertTelemetryDestinationAsync(
            Data.TenantId,
            group.Id,
            "role-matrix");
        var service = await Fixture.DbContext.InsertWebServiceAsync(Data.SeedWebService(group.Id));
        return action with
        {
            Route = action.Route
                .Replace(DestinationPlaceholder, destination.Id, StringComparison.Ordinal)
                .Replace(GroupPlaceholder, group.Id, StringComparison.Ordinal)
                .Replace(ServicePlaceholder, service.Id, StringComparison.Ordinal),
        };
    }
}
