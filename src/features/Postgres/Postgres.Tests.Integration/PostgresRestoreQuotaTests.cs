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

/// <summary>A restore creates a database, so it needs the quota of one, also after an attempt that was interrupted.</summary>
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

    /// <summary>
    ///     Another database asks for the quota, because a repeated attempt would replace the reservation before it expires.
    /// </summary>
    [Fact]
    public async Task An_interrupted_restore_gives_its_quota_back_when_the_reservation_expires()
    {
        var source = await SourceWithRoomForOneMoreAsync();
        await ReserveAndStopAsync();
        var other = ObjectId.GenerateNewId().ToString();
        Assert.IsType<CreatePostgresClusterError.CreateQuota>(
            Assert.IsType<PostgresCreationOutcome.Rejected>(await RestoreAsync(source, targetId: other)).Item);
        var reservations = await Reservations.Find(item => item.TenantId == PostgresTestData.TenantId).ToListAsync();
        var left = reservations.Single(reservation => reservation.State is ActiveQuotaReservationState);
        await Reservations.ReplaceOneAsync(
            reservation => reservation.Id == left.Id,
            left with
            {
                State = new ActiveQuotaReservationState(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddHours(1)),
            });

        var outcome = await RestoreAsync(source, targetId: other);

        Assert.IsType<PostgresCreationOutcome.Created>(outcome);
        Assert.Equal(2, await ClustersInUseAsync());
    }

    [Theory]
    [InlineData(39, false)]
    [InlineData(40, true)]
    public async Task A_restore_needs_the_disk_of_every_instance(long limitGb, bool fits)
    {
        var source = await SourceAsync(QuotaDelta.From(StorageQuota.QuotaKey, limitGb));

        var outcome = await RestoreAsync(source, instances: 3);

        if (fits)
        {
            Assert.IsType<PostgresCreationOutcome.Created>(outcome);
            Assert.Equal(40, await UsageAsync(StorageQuota.QuotaKey));
            return;
        }

        var refused = Assert.IsType<CreatePostgresClusterError.CreateQuota>(
            Assert.IsType<PostgresCreationOutcome.Rejected>(outcome).Item);
        Assert.Equal(
            new QuotaExceeded(StorageQuota.QuotaKey, limitGb, 30, 10),
            Assert.IsType<QuotaReservationError>(refused.Item.Value).Value);
        Assert.Equal(10, await UsageAsync(StorageQuota.QuotaKey));
    }

    private Task<PostgresCreationResult> SourceWithRoomForOneMoreAsync() => SourceAsync(
        QuotaDelta.Create(
        [
            new QuotaValue(PostgresClusterCountQuota.QuotaKey, 2),
            new QuotaValue(StorageQuota.QuotaKey, 20),
        ]));

    private async Task<PostgresCreationResult> SourceAsync(QuotaDelta limits)
    {
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(QuotaDomainFactory.CreatePolicy(PostgresTestData.TenantId, limits, DateTime.UtcNow));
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
                    new CreateQuotaMutation<PostgresQuotaInput>(PostgresQuotaInputModule.create(250, 256, 10, 1))),
                CancellationToken.None);
        Assert.IsAssignableFrom<ReservedQuotaUsage>(reserved.Value);
    }

    private Task<PostgresCreationOutcome> RestoreAsync(
        PostgresCreationResult source,
        int instances = 1,
        string? targetId = null) => Services.GetRequiredService<PostgresClusterCreator>()
        .CreateAsync(
            Command(
                targetId ?? _targetId,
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
                        _) => Task.FromResult(RestoreTargetCreationDecision.Recorded)),
                instances),
            CancellationToken.None);

    private static PostgresCreationCommand Command(
        string id,
        string name,
        string groupId,
        PlacementRequest? placement,
        PostgresCreationAuthority authority,
        int instances = 1) => new(
        PostgresTestData.TenantId,
        id,
        new PostgresCreationConfiguration(
            name,
            groupId,
            17,
            FSharpOption<int>.Some(instances),
            FSharpOption<int>.Some(10),
            PostgresTestData.DefaultStorageProfileId,
            FSharpOption<string>.None,
            placement is null ? FSharpOption<PlacementRequest>.None : FSharpOption<PlacementRequest>.Some(placement),
            FSharpOption<PostgresReplicationMode>.None),
        authority);

    private Task<long> ClustersInUseAsync() => UsageAsync(PostgresClusterCountQuota.QuotaKey);

    private async Task<long> UsageAsync(QuotaKey key)
    {
        var usage = await Fixture.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == PostgresTestData.TenantId)
            .SingleAsync();
        return QuotaValues.GetValue(usage.Values, key);
    }
}
