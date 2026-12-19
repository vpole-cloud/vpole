// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Dns;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Application;
using Pole.Features.Domains.Application.DomainZones;
using Pole.Features.Domains.Application.HostnameBindings;
using Pole.Features.Domains.Application.Realtime;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.Domains.Events;
using Pole.Features.Events.Abstractions;
using Pole.Features.Realtime.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Domains;

[Collection(IntegrationTestCollection.Global4)]
public sealed class DomainMetadataOutboxTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private const string EventName = "pole.domains/v1/domain-metadata-changed";

    [Fact]
    public async Task InvalidCombinedHostnameReturnsTypedFailureBeforeAnyWrites()
    {
        var zone = TenantDomainZoneFactory.CreateManagedReservation(
            Data.TenantId,
            TestData.DefaultDeploymentTargetId,
            "company",
            DnsName.Create("example.test"),
            "company-zone",
            new TenantDomainZoneFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        var zones = Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones");
        await zones.InsertOneAsync(zone);
        var cleanup = new MongoHostnameBindingCleanup(
            Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones"),
            Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings"),
            References,
            TimeProvider.System,
            Fixture.StoreOutboxWrites);
        var create = new MongoCreateCustomHostnameBinding(
            Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones"),
            Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings"),
            cleanup,
            TimeProvider.System,
            Fixture.StoreOutboxWrites);
        var relative = string.Join('.', Enumerable.Repeat(new string('a', 63), 3).Append(new string('b', 50)));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var result = await create.InvokeAsync(
            new CreateCustomHostnameBindingRequest(
                ObjectId.GenerateNewId().ToString(),
                zone.TenantId,
                zone.Id,
                zone.DeploymentTargetId,
                ResourceTypeId.Create("pole/web-service"),
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                relative,
                "too-long"),
            session);
        Assert.IsType<CustomHostnameBindingInvalidRelativeName>(
            Assert.IsType<CustomHostnameBindingError>(result.Value).Value);
        await session.CommitTransactionAsync();
        Assert.Equal(zone.Revision, (await zones.Find(item => item.Id == zone.Id).SingleAsync()).Revision);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<HostnameBinding>("HostnameBindings")
                .CountDocumentsAsync(item => item.TenantDomainZoneId == zone.Id));
        Assert.Equal(0, await DbContext.CountAllOutboxMessagesAsync(EventName));
    }


    [Fact]
    public async Task CallerCommitAbortAndOutboxFailureFenceReservationHints()
    {
        var tenant = Data.TenantId;
        var target = ObjectId.GenerateNewId().ToString();
        var create = Creator();
        var runner = Services.GetRequiredService<MongoRunTransaction>();
        var aborted = await runner.InvokeOutcomeAsync<CreateManagedDomainZoneOutcome>(async (tx, ct) =>
        {
            var result = await create.InvokeAsync(
                new CreateManagedDomainZoneCommand(
                    ObjectId.GenerateNewId().ToString(),
                    tenant,
                    target,
                    "aborted",
                    "aborted",
                    "example.test",
                    1,
                    new AuditUserActor(Data.UserId, Data.UserEmail)),
                tx.Session,
                ct);
            Assert.IsType<TenantDomainZoneSnapshot>(result.Value);
            Assert.Equal(0, await DbContext.CountAllOutboxMessagesAsync(EventName));
            return tx.Abort(result);
        });
        Assert.IsType<TenantDomainZoneSnapshot>(aborted.Value);
        Assert.Equal(
            0,
            await Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones").CountDocumentsAsync(_ => true));
        Assert.Equal(0, await DbContext.CountAllOutboxMessagesAsync(EventName));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.InvokeOutcomeAsync<CreateManagedDomainZoneOutcome>(async (tx, ct) => tx.Commit(
                await Creator(fail: true)
                    .InvokeAsync(
                        new CreateManagedDomainZoneCommand(
                            ObjectId.GenerateNewId().ToString(),
                            tenant,
                            target,
                            "failed",
                            "failed",
                            "example.test",
                            1,
                            new AuditUserActor(Data.UserId, Data.UserEmail)),
                        tx.Session,
                        ct))));
        Assert.Equal(0, await DbContext.CountAllOutboxMessagesAsync(EventName));
        Assert.Equal(
            0,
            await Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones").CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task BindingCleanupEmitsOnlyAcceptedIdsAndRetainsCallerTransaction()
    {
        var tenant = Data.TenantId;
        var zone = TenantDomainZoneFactory.CreateManagedReservation(
            tenant,
            ObjectId.GenerateNewId().ToString(),
            "public",
            DnsName.Create("example.test"),
            "zone-" + ObjectId.GenerateNewId(),
            new TenantDomainZoneFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones").InsertOneAsync(zone);
        var request = new CreateCustomHostnameBindingRequest(
            ObjectId.GenerateNewId().ToString(),
            tenant,
            zone.Id,
            zone.DeploymentTargetId,
            ResourceTypeId.Create("pole/web-service"),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            "binding",
            "binding-" + ObjectId.GenerateNewId());
        var cleanup = new MongoHostnameBindingCleanup(
            Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones"),
            Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings"),
            References,
            TimeProvider.System,
            Fixture.StoreOutboxWrites);
        var create = new MongoCreateCustomHostnameBinding(
            Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones"),
            Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings"),
            cleanup,
            TimeProvider.System,
            Fixture.StoreOutboxWrites);
        var delete = new MongoDeleteHostnameBindingsForResource(cleanup);
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<HostnameBindingSnapshot>((await create.InvokeAsync(request, session)).Value);
            Assert.Equal(0, await DbContext.CountAllOutboxMessagesAsync(EventName));
            await session.CommitTransactionAsync();
        }

        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<HostnameBindingsCleanedUp>(
                (await delete.InvokeAsync(
                    new DeleteHostnameBindingsForResourceRequest(
                        TenantId: tenant,
                        ResourceType: request.ResourceType,
                        ResourceId: request.ResourceId),
                    session: session)).Value);
            await session.AbortTransactionAsync();
        }

        Assert.Equal(1, await DbContext.CountAllOutboxMessagesAsync(EventName));
        Assert.Equal(
            1,
            await Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings").CountDocumentsAsync(_ => true));
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            await delete.InvokeAsync(
                new DeleteHostnameBindingsForResourceRequest(
                    TenantId: tenant,
                    ResourceType: request.ResourceType,
                    ResourceId: request.ResourceId),
                session: session);
            await delete.InvokeAsync(
                new DeleteHostnameBindingsForResourceRequest(
                    TenantId: tenant,
                    ResourceType: request.ResourceType,
                    ResourceId: request.ResourceId),
                session: session);
            await session.CommitTransactionAsync();
        }

        Assert.Equal(2, await DbContext.CountAllOutboxMessagesAsync(EventName));
    }

    [Fact]
    public async Task DomainConsumerIsTenantWideAndTopicRegistersOnce()
    {
        RealtimeChange? notice = null;
        await new NotifyDomainMetadataChangedConsumer((change, _) =>
        {
            notice = change;
            return Task.CompletedTask;
        }).HandleAsync(
            new DomainMetadataChangedEvent("zone", 2, "binding")
            {
                EventCore = EventCore.Create("tenant"),
            });
        Assert.Equal(new RealtimeChange("domains", "tenant"), notice);
        var services = new ServiceCollection().AddDomainsFeature();
        Assert.Equal(
            RealtimeTopic.TenantScoped("domains", DomainsPermissions.Read),
            Assert.Single(services, item => item.ServiceType == typeof(RealtimeTopic)).ImplementationInstance);
    }

    private MongoCreateManagedDomainZoneReservation Creator(bool fail = false) => new(
        Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones"),
        References,
        (
            _, _,
            _) => Task.FromResult<FenceDeploymentTargetWorkloadConfigurationsOutcome>(
            new DeploymentTargetWorkloadConfigurationsFenced()),
        TimeProvider.System,
        async (
            session, writes,
            ct) =>
        {
            await Fixture.StoreOutboxWrites(session, writes, ct);
            if (fail)
                throw new InvalidOperationException("Injected outbox failure.");
        },
        Services.GetRequiredService<AppendTenantAuditRecord>());

    private static Task<ApplyDeploymentTargetReferenceChangesOutcome> References(
        ApplyDeploymentTargetReferenceChangesRequest request,
        IClientSessionHandle session,
        CancellationToken ct = default) =>
        Task.FromResult<ApplyDeploymentTargetReferenceChangesOutcome>(new DeploymentTargetReferencesChanged());
}
