// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Driver;
using Pole.Tests.Integration.FunctionApps;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class FunctionsReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/function-apps";

    // Changes and deletions address the app by its name.
    private readonly Dictionary<string, string> _names = [];

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "function-apps.not-found";

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var app = await Fixture.Database.InsertPreparedFunctionAppAsync(tenantId, resourceGroupId, name);
        _names.Add(app.Id, name);
        return app.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) =>
        Fixture.Database.FunctionApps().CountDocumentsAsync(app => app.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) =>
    [
        $"{Route}/{resourceId}",
        $"{Route}/{resourceId}/revisions",
        $"{Route}/{resourceId}/invocations?take=10",
        $"{Route}/{resourceId}/invocations?take=10&failedOnly=true",
        $"{Route}/{resourceId}/usage",
    ];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var app = await Fixture.Database
            .FunctionApps()
            .Find(item => item.TenantId == tenantId && item.Id == resourceId)
            .SingleAsync();
        return $"state={app.DesiredState};status={app.Status};next={app.NextRevisionNumber};" +
            $"fence={app.PlanningFence};updated={app.UpdatedAtUtc:O}";
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId) =>
    [
        ProbeWrite(resourceId),
        new GuardedAction(
            "delete",
            "DELETE",
            $"{Route}/{_names[resourceId]}",
            FunctionsPermissions.Delete,
            TenantRole.Member),
        // Without a revision there is nothing to repeat, so the authorized call changes nothing.
        new GuardedAction(
            "redeploy",
            "POST",
            $"{Route}/{_names[resourceId]}/redeploy",
            FunctionsPermissions.Write,
            TenantRole.Member),
        new GuardedAction(
            "retry invocation",
            "POST",
            $"{Route}/{resourceId}/invocations/{GuardedAction.NewId()}:retry",
            FunctionsPermissions.Write,
            TenantRole.Member),
        new GuardedAction(
            "run timer",
            "POST",
            $"{Route}/{_names[resourceId]}/handlers/cleanup:run",
            FunctionsPermissions.Write,
            TenantRole.Member,
            Json(new RunFunctionTimerBody("key-1"))),
    ];

    // An unknown compute profile is refused once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "update",
        "PUT",
        $"{Route}/{_names[resourceId]}",
        FunctionsPermissions.Write,
        TenantRole.Member,
        Json(new UpdateFunctionAppRequestBody(RevisionRequest(), [], new UpdateFunctionAppPlacement("another"))));

    protected override bool CreatesByGroupName => true;

    protected override GuardedAction Create(string resourceGroupId) => new(
        "create",
        "POST",
        Route,
        FunctionsPermissions.Write,
        TenantRole.Member,
        Json(
            new CreateFunctionAppRequestBody(
                "scoped-create",
                "scoped-create",
                new[] { VisibleA, Hidden }.Single(group => group.Id == resourceGroupId).Name,
                RevisionRequest(),
                [])));

    // The API reads enums by name.
    private static JsonElement Json<TBody>(TBody body) => JsonSerializer.SerializeToElement(
        body,
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });

    private static FunctionAppSpec RevisionRequest() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "webhook",
                4,
                new HttpFunctionTriggerRequest("orders/{id}", ["POST"], FunctionExposure.Public)),
        ]);
}
