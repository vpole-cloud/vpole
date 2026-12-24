// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application;
using Pole.Features.RedisServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class RedisServicesReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/redis-services";
    private static readonly string StorageProfileId = ObjectId.GenerateNewId().ToString();

    // An update addresses the service by its name.
    private readonly Dictionary<string, string> _names = [];

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "redis-services.not-found";

    protected override async Task<string> SeedResourceAsync(string tenantId, string resourceGroupId, string name)
    {
        var redis = await Fixture.Database.InsertRedisAsync(tenantId, resourceGroupId, name, StorageProfileId);
        _names.Add(redis.Id, name);
        return redis.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) =>
        Fixture.Database.RedisServices().CountDocumentsAsync(redis => redis.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) => [$"{Route}/{resourceId}"];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var redis = await Fixture.Database.RedisServices()
            .Find(item => item.TenantId == tenantId && item.Id == resourceId)
            .SingleAsync();
        return $"revision={redis.Revision};lifecycle={redis.Lifecycle.GetType().Name};size={redis.Spec.Storage.SizeGb}";
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId) =>
    [
        ProbeWrite(resourceId),
        new GuardedAction(
            "delete",
            "DELETE",
            $"{Route}/{resourceId}",
            RedisServicesPermissions.Delete,
            TenantRole.Member),
    ];

    // Another storage profile is rejected once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "update",
        "PUT",
        $"{Route}/{_names[resourceId]}",
        RedisServicesPermissions.Write,
        TenantRole.Member,
        new
        {
            tags = Array.Empty<string>(),
            storage = new { sizeGb = 1, profile = "another" },
        });

    protected override GuardedAction Create(string resourceGroupId) => new(
        "create",
        "POST",
        Route,
        RedisServicesPermissions.Write,
        TenantRole.Member,
        new
        {
            name = "scoped-create",
            resourceGroup = new[] { VisibleA, Hidden }.Single(group => group.Id == resourceGroupId).Name,
            storage = new { sizeGb = 1, profile = "standard" },
            tags = Array.Empty<string>(),
        });

    protected override bool CreatesByGroupName => true;
}
