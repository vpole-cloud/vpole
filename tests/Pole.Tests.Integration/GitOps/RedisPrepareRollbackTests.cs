// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Domain;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class RedisPrepareRollbackTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private bool rejectPlacement;

    /// <summary>Refuses one placement after it was written, when everything before it is in the transaction too.</summary>
    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        var create = services.Last(item => item.ServiceType == typeof(CreateResourceDeployment)).ImplementationFactory!;
        services.AddScoped<CreateResourceDeployment>(provider => async (
            request, session,
            ct) =>
        {
            var result = await ((CreateResourceDeployment)create(provider))(request, session, ct);
            if (!rejectPlacement)
                return result;

            Assert.IsType<PlacementSummaryDto>(result.Value);
            var prepared = await RedisResources.Find(session, item => item.Id == request.ResourceId).SingleAsync(ct);
            Assert.IsType<PreparedRedisLifecycle>(prepared.Lifecycle);
            var placement = await DbContext.ResourceDeployments
                .Find(session, item => item.Id == request.DeploymentId)
                .SingleAsync(ct);
            Assert.IsType<PreparedResourceDeploymentState>(placement.State);
            rejectPlacement = false;
            return new CreateResourceDeploymentError(new ResourcePlacementUnavailable(request.ResourceGroupId));
        });
    }

    [Fact]
    public async Task RedisPrepareRollsBackRootPlacementRegistrationQuotaAndEventsOnPlacementFailure()
    {
        await SeedRedisPlanningCatalog();
        rejectPlacement = true;

        var result = await Apply(RedisSnapshot());

        Assert.False(rejectPlacement);
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        Assert.Equal(
            0,
            await RedisResources.CountDocumentsAsync(Builders<Redis>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.Equal(
            0,
            await DbContext.ResourceDeployments.CountDocumentsAsync(item =>
                item.TenantId == Data.TenantId && item.ResourceType == "pole/redis"));
        Assert.Equal(
            0,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(item =>
                item.TenantId == Data.TenantId && item.DisplayName == "cache"));
        Assert.Equal(
            0,
            await DbContext.OutboxMessages.CountDocumentsAsync(item =>
                item.TenantId == Data.TenantId && item.EventType == "pole.redis/v1/redis-service-created"));
        Assert.False(
            await Fixture.Database
                .TenantAuditRecords()
                .Find(item => item.TenantId == Data.TenantId && item.ActionId.StartsWith("pole/redis."))
                .AnyAsync());
        var owned = await Inventory.Find(item => item.TenantId == Data.TenantId && item.Kind == "RedisService")
            .SingleAsync();
        Assert.Equal(GitResourceMaterialization.Allocated, owned.Materialization);
        Assert.Null(owned.Projections.Applied);
        var receipt = await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.RunId == result.Context!.RunId && item.Kind == "RedisService" &&
                item.Phase == nameof(DeclarationPhase.Prepare))
            .SingleAsync();
        var usages = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.DoesNotContain(
            usages.SelectMany(item => item.Values),
            item => item.Key.Value == "RedisServiceCount" && item.Value != 0);
        Assert.False(receipt.Changed);
        Assert.Equal("PlacementUnavailable", receipt.Blocker);
    }
}
