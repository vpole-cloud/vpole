// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Features.Backups.Contracts;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

/// <summary>The server stopped after it reserved the quota of a restore and before it created the database.</summary>
public sealed class PostgresRestoreQuotaTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private readonly string _targetId = ObjectId.GenerateNewId().ToString();

    private IMongoCollection<QuotaReservation> Reservations =>
        Fixture.Database.GetCollection<QuotaReservation>("QuotaReservations");

    [Fact]
    public async Task A_repeated_restore_is_not_refused_because_of_its_own_interrupted_attempt()
    {
        var source = await SourceWithRoomForOneMoreAsync();
        await ReserveAndStopAsync();

        var outcome = await RestoreAsync(source);

        Assert.IsType<PostgresCreationOutcome.Created>(outcome);
        Assert.Equal(2, await ClustersInUseAsync());
    }

    [Fact]
    public async Task An_interrupted_restore_gives_its_quota_back_when_the_reservation_expires()
    {
        var source = await SourceWithRoomForOneMoreAsync();
        await ReserveAndStopAsync();
        var reservations = await Reservations.Find(item => item.TenantId == PostgresTestData.TenantId).ToListAsync();
        var left = reservations.Single(reservation => reservation.State is ActiveQuotaReservationState);
        await Reservations.ReplaceOneAsync(
            reservation => reservation.Id == left.Id,
            left with
            {
                State = new ActiveQuotaReservationState(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddHours(1)),
            });

        var outcome = await RestoreAsync(source);

        Assert.IsType<PostgresCreationOutcome.Created>(outcome);
        Assert.Equal(2, await ClustersInUseAsync());
    }

    private async Task<PostgresCreationResult> SourceWithRoomForOneMoreAsync()
    {
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    PostgresTestData.TenantId,
                    QuotaDelta.From(PostgresClusterCountQuota.QuotaKey, 2),
                    DateTime.UtcNow));
        var created = await Services.GetRequiredService<PostgresClusterCreator>()
            .CreateAsync(
                Command(
                    ObjectId.GenerateNewId().ToString(),
                    "source",
                    group.Id,
                    null,
                    PostgresCreationAuthority.NewNewCluster(
                        "postgres-secret",
                        PostgresAudit.user(PostgresTestData.User))),
                CancellationToken.None);
        return Assert.IsType<PostgresCreationOutcome.Created>(created).Item;
    }

    private async Task ReserveAndStopAsync()
    {
        // A stopped process disposes nothing, so the reservation stays active.
        var reserved = await Services.GetRequiredService<IQuotaUsageReservation>()
            .ReserveAsync(
                new ReserveQuotaUsageRequest<PostgresQuotaInput>(
                    PostgresTestData.TenantId,
                    PostgresQuotaResourceKey.create(_targetId),
                    new CreateQuotaMutation<PostgresQuotaInput>(PostgresQuotaInputModule.create(250, 256, 1))),
                CancellationToken.None);
        Assert.IsAssignableFrom<ReservedQuotaUsage>(reserved.Value);
    }

    private Task<PostgresCreationOutcome> RestoreAsync(PostgresCreationResult source) => Services
        .GetRequiredService<PostgresClusterCreator>()
        .CreateAsync(
            Command(
                _targetId,
                "restored",
                source.Cluster.ResourceGroupId,
                new PlacementRequest(source.Deployment.IsolationScopeId),
                PostgresCreationAuthority.NewRecovery(
                    new PostgresRecoveryOrigin(
                        ObjectId.GenerateNewId().ToString(),
                        ObjectId.GenerateNewId().ToString(),
                        "server",
                        new PostgresCopyRecoveryTarget("20261227T010000")),
                    new PostgresRestorePlacement(source.Deployment.DeploymentTargetId, source.Deployment.RuntimeCellId),
                    (
                        _, _,
                        _) => Task.FromResult(RestoreTargetCreationDecision.Recorded))),
            CancellationToken.None);

    private static PostgresCreationCommand Command(
        string id,
        string name,
        string groupId,
        PlacementRequest? placement,
        PostgresCreationAuthority authority) => new(
        PostgresTestData.TenantId,
        id,
        new PostgresCreationConfiguration(
            name,
            groupId,
            17,
            FSharpOption<int>.Some(1),
            FSharpOption<int>.Some(10),
            PostgresTestData.DefaultStorageProfileId,
            FSharpOption<string>.None,
            placement is null ? FSharpOption<PlacementRequest>.None : FSharpOption<PlacementRequest>.Some(placement),
            FSharpOption<PostgresReplicationMode>.None),
        authority);

    private async Task<long> ClustersInUseAsync()
    {
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == PostgresTestData.TenantId)
            .SingleAsync();
        return QuotaValues.GetValue(usage.Values, PostgresClusterCountQuota.QuotaKey);
    }
}
