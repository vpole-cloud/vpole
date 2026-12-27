// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Quotas.Application.Reservations;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.RedisServices.Application.Common;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>The worker stopped after it reserved the quota of a new resource. The next attempt uses the same resource ID.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class RedisInterruptedCreationTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private bool interrupted;

    /// <summary>Leaves one more reservation of the same creation, as the stopped worker does.</summary>
    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        var reserve = services.Last(item => item.ServiceType == typeof(ReserveQuotaReservation)).ImplementationFactory!;
        services.AddScoped<ReserveQuotaReservation>(provider => async (
            tenantId, delta,
            resourceKey, replacesEarlierAttempt,
            ct) =>
        {
            var inner = (ReserveQuotaReservation)reserve(provider);
            if (!interrupted && delta[RedisServiceCountQuota.QuotaKey] > 0)
            {
                interrupted = true;
                var left = await inner(tenantId, delta, resourceKey, replacesEarlierAttempt, ct);
                Assert.IsType<QuotaReservationLease>(left.Value);
            }

            return await inner(tenantId, delta, resourceKey, replacesEarlierAttempt, ct);
        });
    }

    [Fact]
    public async Task A_repeated_Git_creation_is_not_refused_because_of_its_own_interrupted_attempt()
    {
        await SeedRedisPlanningCatalog();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.From(RedisServiceCountQuota.QuotaKey, 1),
                    DateTime.UtcNow));

        var result = await Apply(RedisSnapshot());

        Assert.True(interrupted);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        Assert.Equal(1, QuotaValues.GetValue(usage.Values, RedisServiceCountQuota.QuotaKey));
    }
}
