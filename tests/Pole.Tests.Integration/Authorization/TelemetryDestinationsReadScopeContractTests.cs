// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Domain;
using Pole.Features.Telemetry.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The shared contract for telemetry destinations, plus the Secrets they send with their data: creating and
///     changing a destination need write access to every referenced Secret.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class TelemetryDestinationsReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/telemetry/destinations";
    private const long StaleRevision = 999;

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "telemetry.destination-not-found";

    protected override bool ListFiltersByResourceGroup => false;

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name) => (await Fixture.DbContext.InsertTelemetryDestinationAsync(tenantId, resourceGroupId, name)).Id;

    protected override Task<long> CountResourcesAsync(string tenantId) => Fixture.Database
        .TelemetryDestinations()
        .CountDocumentsAsync(destination => destination.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) =>
        [$"{Route}/{resourceId}", $"{Route}/{resourceId}/users"];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId) => (await Fixture
        .Database
        .TelemetryDestinations()
        .Find(item => item.TenantId == tenantId && item.Id == resourceId)
        .SingleAsync()).ToJson();

    protected override IEnumerable<GuardedAction> Writes(string resourceId) =>
    [
        ProbeWrite(resourceId),
        new GuardedAction(
            "delete",
            "DELETE",
            $"{Route}/{resourceId}?expectedRevision={StaleRevision}",
            TelemetryPermissions.DestinationsDelete,
            TenantRole.Member),
    ];

    // A stale expected revision is a conflict once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => Update(resourceId, null);

    protected override GuardedAction Create(string resourceGroupId) => CreateWith(resourceGroupId, null);

    [Fact]
    public async Task A_secret_in_a_hidden_group_is_the_secrets_not_found()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id);
        var secret = await SeedSecretAsync(Hidden.Id);
        var destination = await SeedResourceAsync(Data.TenantId, VisibleA.Id, "own");
        var before = await StoredStateAsync(Data.TenantId, destination);
        var count = await CountResourcesAsync(Data.TenantId);

        var create = CreateWith(VisibleA.Id, secret);
        Assert.Contains("secrets.not-found", await AssertNotFoundAsync(HttpMethod.Post, create.Route, create.Body));
        var update = Update(destination, secret);
        Assert.Contains("secrets.not-found", await AssertNotFoundAsync(HttpMethod.Put, update.Route, update.Body));

        Assert.Equal(count, await CountResourcesAsync(Data.TenantId));
        Assert.Equal(before, await StoredStateAsync(Data.TenantId, destination));
    }

    [Fact]
    public async Task Creating_and_changing_need_write_access_to_the_secret_in_its_group()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [VisibleA.Id] = TenantRole.Member, [VisibleC.Id] = TenantRole.Viewer });
        var secret = await SeedSecretAsync(VisibleC.Id);
        var destination = await SeedResourceAsync(Data.TenantId, VisibleA.Id, "own");
        var before = await StoredStateAsync(Data.TenantId, destination);
        var count = await CountResourcesAsync(Data.TenantId);

        await AssertForbiddenAsync(CreateWith(VisibleA.Id, secret) with { Permission = SecretsPermissions.Write });
        await AssertForbiddenAsync(Update(destination, secret) with { Permission = SecretsPermissions.Write });

        Assert.Equal(count, await CountResourcesAsync(Data.TenantId));
        Assert.Equal(before, await StoredStateAsync(Data.TenantId, destination));
    }

    private static GuardedAction CreateWith(string resourceGroupId, string? secretId) => new(
        "create",
        "POST",
        Route,
        TelemetryPermissions.DestinationsWrite,
        TenantRole.Member,
        new
        {
            name = "scoped-create",
            resourceGroupId,
            isolationScopeId = ObjectId.GenerateNewId().ToString(),
            settings = Settings(secretId),
        });

    private static GuardedAction Update(string resourceId, string? secretId) => new(
        "update",
        "PUT",
        $"{Route}/{resourceId}",
        TelemetryPermissions.DestinationsWrite,
        TenantRole.Member,
        new { expectedRevision = StaleRevision, settings = Settings(secretId) });

    private static object Settings(string? secretId) => new
    {
        kind = "External",
        endpoint = "https://otlp.example.test",
        protocol = "Grpc",
        headers = secretId is null
            ? []
            : new[] { new { name = "authorization", value = new { secretId, key = "token" } } },
        tls = new { mode = "SystemTrust" },
    };

    private async Task<string> SeedSecretAsync(string resourceGroupId)
    {
        var secret = SecretFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            Data.TenantId,
            resourceGroupId,
            ObjectId.GenerateNewId().ToString(),
            "exporter",
            "tests",
            ["token"],
            DateTime.UtcNow);
        await Fixture.Database.GetCollection<Secret>("Secrets").InsertOneAsync(secret);
        return secret.Id;
    }
}
