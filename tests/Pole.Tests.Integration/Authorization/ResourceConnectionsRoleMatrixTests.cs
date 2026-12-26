// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceConnectionsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    private const string ConnectionPlaceholder = "{connection}";
    private const string SourcePlaceholder = "{source}";
    private const string DestinationPlaceholder = "{destination}";

    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list resource connections",
                "GET",
                "/api/v1/resource-connections",
                ResourceConnectionsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "read resource connection",
                "GET",
                $"/api/v1/resource-connections/{ConnectionPlaceholder}",
                ResourceConnectionsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "discover connection endpoints",
                "GET",
                "/api/v1/resource-connections/endpoints?resourceType=pole%2Fredis" +
                $"&resourceId={DestinationPlaceholder}&sourceResourceType=pole%2Fweb-service&sourceResourceId={SourcePlaceholder}",
                ResourceConnectionsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "create resource connection",
                "POST",
                "/api/v1/resource-connections",
                ResourceConnectionsPermissions.Write,
                TenantRole.Member,
                new
                {
                    name = "role-matrix-create",
                    source = new { kind = "WebService", name = "role-matrix" },
                    destination = new { kind = "RedisService", name = "role-matrix" },
                    endpoint = "redis",
                }),
            new GuardedAction(
                "delete resource connection",
                "DELETE",
                "/api/v1/resource-connections/role-matrix",
                ResourceConnectionsPermissions.Delete,
                TenantRole.Member),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    /// <summary>A connection and the resources it names are authorized in their stored groups, so they must exist.</summary>
    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var source = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, Data.TenantId, "role-matrix", GuardedAction.NewId()));
        var destination = await Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            group.Id,
            "role-matrix",
            ObjectId.GenerateNewId().ToString());
        var connection = await Fixture.Database.InsertResourceConnectionAsync(
            Data.TenantId,
            "role-matrix",
            source.Id,
            group.Id,
            destination.Id,
            group.Id);

        string Replace(string value) => value.Replace(ConnectionPlaceholder, connection.Id, StringComparison.Ordinal)
            .Replace(SourcePlaceholder, source.Id, StringComparison.Ordinal)
            .Replace(DestinationPlaceholder, destination.Id, StringComparison.Ordinal);

        return action with
        {
            Route = Replace(action.Route),
            Body = action.Body is null
                ? null
                : JsonSerializer.Deserialize<JsonObject>(Replace(JsonSerializer.Serialize(action.Body))),
        };
    }
}
