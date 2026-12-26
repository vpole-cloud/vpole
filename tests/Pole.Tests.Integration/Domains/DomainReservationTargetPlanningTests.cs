// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Admission;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Domains;

[Collection(IntegrationTestCollection.Global)]
public sealed class DomainReservationTargetPlanningTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    public override Task InitializeAsync() => base.InitializeAsync();

    public override Task DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task Reservation_planning_pins_target_configuration_and_fences_without_business_changes()
    {
        var target = PublicTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        var provider = new MongoDomainReservationTargetPlanning(Fixture.DbContext.DeploymentTargets);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var snapshot = Assert.IsType<DomainReservationTargetPlanningSnapshot>(
            (await provider.ReadAsync(
                new DomainReservationTargetPlanningRequest(Data.TenantId, target.Id, AlreadyReserved: false),
                session,
                default)).Value);
        Assert.IsType<DomainReservationTargetPlanningFenced>(
            (await provider.FenceAsync(snapshot, session, default)).Value);
        await session.CommitTransactionAsync();
        var stored = await Fixture.DbContext.DeploymentTargets.Find(item => item.Id == target.Id).SingleAsync();
        Assert.Equal(target.Revision, stored.Revision);
        Assert.Equal(target.WorkloadConfiguration.Revision, stored.WorkloadConfiguration.Revision);
        Assert.Equal(target.ReferenceFence + 1, stored.ReferenceFence);

        await Fixture.DbContext.DeploymentTargets.ReplaceOneAsync(
            item => item.Id == target.Id,
            stored.SetEnabled(false, DateTime.UtcNow));
        session.StartTransaction();
        Assert.IsType<DomainReservationTargetPlanningChanged>(
            (await provider.FenceAsync(snapshot, session, default)).Value);
        Assert.IsType<DomainReservationTargetPlanningUnavailable>(
            (await provider.ReadAsync(snapshot.Request, session, default)).Value);

        // The zone keeps working while the target takes nothing new.
        var reserved = Assert.IsType<DomainReservationTargetPlanningSnapshot>(
            (await provider.ReadAsync(snapshot.Request with { AlreadyReserved = true }, session, default)).Value);
        Assert.IsType<DomainReservationTargetPlanningFenced>(
            (await provider.FenceAsync(reserved, session, default)).Value);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task Reservation_requires_public_ingress_and_rollback_keeps_reference_fence()
    {
        var target = PublicTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        var provider = new MongoDomainReservationTargetPlanning(Fixture.DbContext.DeploymentTargets);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var snapshot = Assert.IsType<DomainReservationTargetPlanningSnapshot>(
            (await provider.ReadAsync(
                new DomainReservationTargetPlanningRequest(Data.TenantId, target.Id, AlreadyReserved: false),
                session,
                default)).Value);
        await provider.FenceAsync(snapshot, session, default);
        await session.AbortTransactionAsync();
        Assert.Equal(
            target.ReferenceFence,
            (await Fixture.DbContext.DeploymentTargets.Find(item => item.Id == target.Id).SingleAsync())
            .ReferenceFence);
        await Fixture.DbContext.DeploymentTargets.ReplaceOneAsync(
            item => item.Id == target.Id,
            target with { WorkloadConfiguration = target.WorkloadConfiguration with { Ingress = null } });
        session.StartTransaction();
        var unavailable = Assert.IsType<DomainReservationTargetPlanningUnavailable>(
            (await provider.ReadAsync(snapshot.Request, session, default)).Value);
        Assert.IsType<DeploymentTargetPublicIngressUnavailable>(unavailable.Error.Value);
        await session.AbortTransactionAsync();
    }

    private static DeploymentTarget PublicTarget() =>
        (TestData.SeedDeploymentTarget(ObjectId.GenerateNewId().ToString()) with
        {
            WorkloadConfiguration = DeploymentTargetWorkloadConfiguration.Create(
                DeploymentTargetIngressConfiguration.Create("traefik", "issuer", "apps.example.test"),
                new DeploymentTargetNetworkSources(
                    ImmutableDictionary<string, DeploymentTargetNetworkSource>.Empty.Add(
                        "public-ingress",
                        DeploymentTargetCidrNetworkSource.Create("192.0.2.0/24")))),
        }).AttestForTests();
}
