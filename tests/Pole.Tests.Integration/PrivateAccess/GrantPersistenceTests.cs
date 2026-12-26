// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Database;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.PrivateAccess.Application;
using Pole.Features.PrivateAccess.Application.Consumers;
using Pole.Features.PrivateAccess.Application.Endpoints;
using Pole.Features.PrivateAccess.Application.Grants;
using Pole.Features.PrivateAccess.Application.Sessions;
using Pole.Features.PrivateAccess.Contracts;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.PrivateAccess.Migrations;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Application;
using Pole.Features.Tenants.Domain;
using Pole.Features.Tenants.Events;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using PrivateAccessSessionCleaned = Pole.Features.PrivateAccess.Contracts.PrivateAccessSessionCleaned;

namespace Pole.Tests.Integration.PrivateAccess;

[Collection(IntegrationTestCollection.Global3)]
public sealed class GrantPersistenceTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string TenantId = "66a000000000000000000001";
    private const string OtherTenantId = "66a000000000000000000002";
    private const string ResourceId = "66a000000000000000000003";
    private const string DeploymentId = "66a000000000000000000004";
    private const string GroupId = "66a000000000000000000005";
    private const string OtherGroupId = "66a000000000000000000006";
    private const string ActorId = "actor";
    private const string SubjectId = "subject";
    private static readonly ResourceTypeId ResourceType = ResourceTypeId.Create("pole/redis");
    private readonly EndpointCapability endpointCapability = new();
    private ResourceDeploymentStatus accessPlacementStatus = ResourceDeploymentStatus.Applied;
    private bool accessPlacementServes = true;
    private ResourceDeploymentStatus runtimePlacementStatus = ResourceDeploymentStatus.Applied;
    private bool runtimePlacementServes = true;
    private long deploymentRevision = 1;
    private int placementBatchReads;
    private int resourceBatchReads;
    private ServiceProvider provider = null!;
    private bool targetAttested = true;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.DbContext.Tenants.InsertManyAsync(
        [
            TenantFactory.Create("One", TenantId) with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(TenantId, ActorId, "actor@example.com", TenantRole.Admin),
                    TenantFactory.CreateMember(TenantId, SubjectId, "subject@example.com", TenantRole.Viewer)),
            },
            TenantFactory.Create("Two", OtherTenantId) with
            {
                Members = ImmutableList.Create(
                    TenantFactory.CreateMember(OtherTenantId, ActorId, "actor@example.com", TenantRole.Admin),
                    TenantFactory.CreateMember(OtherTenantId, SubjectId, "subject@example.com", TenantRole.Viewer)),
            },
        ]);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Fixture.Client);
        services.AddSingleton(Fixture.Database);
        services.AddSingleton<MongoRunTransaction>();
        services.AddSingleton<StoreOutboxWrites>(Fixture.StoreOutboxWrites);
        services.AddTenantsFeature();
        services.AddPrivateAccessFeature();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddSingleton<FenceRegisteredResource>((
            request, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<RegisteredResource?>(
                new RegisteredResource(
                    "registration",
                    TenantId,
                    GroupId,
                    ResourceType,
                    ResourceId,
                    "Redis",
                    null,
                    DateTime.UtcNow,
                    DateTime.UtcNow));
        });
        services.AddSingleton<LoadRegisteredResources>((request, _) =>
        {
            resourceBatchReads++;
            // The resource of every grant is still registered, under its display name.
            return Task.FromResult<IReadOnlyList<RegisteredResource>>(
                request.TenantId == TenantId &&
                request.Resources.SequenceEqual([new RegisteredResourceIdentity(ResourceType, ResourceId)])
                    ?
                    [
                        new RegisteredResource(
                            "registration",
                            TenantId,
                            GroupId,
                            ResourceType,
                            ResourceId,
                            "Redis",
                            null,
                            DateTime.UtcNow,
                            DateTime.UtcNow)
                    ]
                    : []);
        });
        services.AddSingleton<LoadExactResourceDeploymentAccessPlacement>((
            request, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult(
                request.TenantId == TenantId
                    ? new ResourceDeploymentAccessPlacement(
                        TenantId,
                        ResourceType.Value,
                        ResourceId,
                        GroupId,
                        DeploymentId,
                        "target",
                        "cell",
                        "scope",
                        "namespace",
                        deploymentRevision,
                        1,
                        accessPlacementStatus,
                        ResourceDeploymentDesiredOperation.Apply,
                        accessPlacementServes)
                    : null);
        });
        services.AddSingleton<LoadExactResourceDeploymentRuntimePlacement>((request, _) => Task.FromResult(
            request.TenantId == TenantId && request.ResourceId == ResourceId && request.DeploymentId == DeploymentId
                ? new ResourceDeploymentRuntimePlacementDto(
                    DeploymentId,
                    ResourceId,
                    "cell",
                    "target",
                    "namespace",
                    deploymentRevision,
                    1,
                    null!,
                    ResourceDeploymentStatus.Applied,
                    ResourceDeploymentDesiredOperation.Apply,
                    "scope",
                    true)
                : null));
        services.AddSingleton<LoadResourceDeploymentRuntimePlacements>((request, _) =>
        {
            placementBatchReads++;
            return Task.FromResult<IReadOnlyList<ResourceDeploymentRuntimePlacementDto>>(
                request.TenantId == TenantId && request.ResourceIds.Contains(ResourceId)
                    ?
                    [
                        new ResourceDeploymentRuntimePlacementDto(
                            DeploymentId,
                            ResourceId,
                            "cell",
                            "target",
                            "namespace",
                            deploymentRevision,
                            1,
                            null!,
                            runtimePlacementStatus,
                            ResourceDeploymentDesiredOperation.Apply,
                            "scope",
                            runtimePlacementServes),
                    ]
                    : []);
        });
        services.AddSingleton<FenceDeploymentTargetPrivateAccess>((
            targetId, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<FenceDeploymentTargetPrivateAccessOutcome>(
                targetAttested
                    ? new PrivateAccessDeploymentTargetReady(targetId, 1)
                    : new PrivateAccessDeploymentTargetUnavailable());
        });
        services.AddSingleton<ApplyDeploymentTargetReferenceChanges>((
            request, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<ApplyDeploymentTargetReferenceChangesOutcome>(
                new DeploymentTargetReferencesChanged());
        });
        services.AddSingleton<IResourceConnectionDestinationCapability>(endpointCapability);
        provider = services.BuildServiceProvider();
    }

    public override Task DisposeAsync()
    {
        provider.Dispose();
        return base.DisposeAsync();
    }

    [Fact]
    public async Task Verifying_placement_that_still_serves_its_applied_generation_can_receive_a_grant()
    {
        accessPlacementStatus = ResourceDeploymentStatus.Reconciling;

        var outcome = await provider.GetRequiredService<PersistPrivateAccessGrant>()(Command());

        Assert.IsType<PrivateAccessGrant>(outcome.Value);
    }

    [Fact]
    public async Task Prepared_placement_cannot_receive_a_private_access_grant()
    {
        accessPlacementStatus = ResourceDeploymentStatus.Prepared;
        accessPlacementServes = false;
        var outcome = await provider.GetRequiredService<PersistPrivateAccessGrant>()(Command());
        Assert.IsType<PrivateAccessResourceUnavailable>(outcome.Value);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
                .CountDocumentsAsync(Builders<PrivateAccessGrant>.Filter.Empty));
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
                .CountDocumentsAsync(Builders<PrivateAccessAudit>.Filter.Empty));
        Assert.Equal(
            0,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty));
    }

    [Fact]
    public async Task Create_WritesGrantTenantAuditAndOutboxAtomically()
    {
        var outcome = await provider.GetRequiredService<PersistPrivateAccessGrant>()(Command());
        var grant = Assert.IsType<PrivateAccessGrant>(outcome.Value);
        Assert.Equal(TenantId, grant.TenantId);
        Assert.IsType<ActivePrivateAccessGrant>(grant.State);
        Assert.Single(
            await Fixture.Database
                .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
                .Find(Builders<PrivateAccessGrant>.Filter.Empty)
                .ToListAsync());
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
                .CountDocumentsAsync(Builders<PrivateAccessAudit>.Filter.Empty));
        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(TenantId, grant.Id));
        Assert.Equal("pole/private-access-grant.created", record.ActionId);
        Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
        Assert.Equal(new UserAuditActorRecord(ActorId, "actor@example.com"), record.Actor);
        Assert.Equal(
            [
                new AuditSubjectRecord(ResourceType.Value, ResourceId, "Redis", GroupId, null),
                new AuditSubjectRecord("pole/private-access-grant", grant.Id, "redis", GroupId, null),
            ],
            record.Subjects);
        Assert.Equal(
            [
                new AuditChangeRecord("user", new AuditChangeValuesRecord(null, SubjectId)),
                new AuditChangeRecord("endpoint", new AuditChangeValuesRecord(null, "redis")),
                new AuditChangeRecord(
                    "expiresAt",
                    new AuditChangeValuesRecord(null, grant.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture))),
            ],
            record.Changes);
        Assert.Equal(
            1,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty));
        var roundTrip = BsonSerializer.Deserialize<PrivateAccessGrant>(grant.ToBson());
        Assert.IsType<ActivePrivateAccessGrant>(roundTrip.State);
        Assert.IsType<RevokedPrivateAccessGrant>(
            BsonSerializer.Deserialize<PrivateAccessGrant>(grant.Revoke(ActorId, DateTime.UtcNow).ToBson()).State);
    }

    [Fact]
    public async Task Create_RejectsActorWithoutAdminRoleAndMissingSubject_WithoutWrites()
    {
        var viewer = await provider.GetRequiredService<PersistPrivateAccessGrant>()(
            Command() with { ActorUserId = SubjectId });
        Assert.IsType<PrivateAccessManageRoleRequired>(viewer.Value);
        var absent = await provider.GetRequiredService<PersistPrivateAccessGrant>()(
            Command() with { SubjectUserId = "absent" });
        Assert.IsType<PrivateAccessSubjectNotMember>(absent.Value);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
                .CountDocumentsAsync(Builders<PrivateAccessGrant>.Filter.Empty));
        Assert.Equal(
            0,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty));
    }

    [Fact]
    public async Task Create_RejectsCrossTenantDeployment_WithoutWrites()
    {
        var outcome = await provider.GetRequiredService<PersistPrivateAccessGrant>()(
            Command() with { TenantId = OtherTenantId });
        Assert.IsType<PrivateAccessResourceUnavailable>(outcome.Value);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
                .CountDocumentsAsync(Builders<PrivateAccessGrant>.Filter.Empty));
    }

    [Fact]
    public async Task SessionTicket_IsStoredHashedAndRedeemsOnlyOnce()
    {
        var grant = await CreateGrantAsync();
        var tenantRecords = await Fixture.Database.TenantAuditRecords().CountDocumentsAsync(_ => true);
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        var stored = await Fixture.Database
            .GetCollection<PrivateAccessSession>("PrivateAccessSessions")
            .Find(item => item.Id == issued.SessionId)
            .SingleAsync();
        Assert.NotEqual(issued.Ticket, stored.Ticket.Hash);
        Assert.IsType<PrivateAccessTicketPending>(stored.State);
        Assert.True(issued.ExpiresAtUtc <= DateTime.UtcNow.AddSeconds(30));

        var redeem = provider.GetRequiredService<RedeemPrivateAccessSession>();
        var lease = Assert.IsType<PrivateAccessLeaseSnapshot>((await redeem(issued.Ticket)).Value);
        Assert.Equal(grant.Id, lease.GrantId);
        Assert.Equal("target", lease.DeploymentTargetId);
        Assert.Equal("redis-service", lease.ServiceName);
        Assert.Equal(6379, lease.ServicePort.Value);
        Assert.True(lease.ExpiresAtUtc <= DateTime.UtcNow.AddSeconds(10));
        Assert.IsType<PrivateAccessTicketUsed>((await redeem(issued.Ticket)).Value);

        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        var started = await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId);
        Assert.IsType<PrivateAccessSessionStarted>(started.Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionClosed>(
            (await provider.GetRequiredService<ClosePrivateAccessSession>()(
                issued.SessionId,
                PrivateAccessSessionCloseReason.ClientDisconnected)).Value);
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        var audit = await Fixture.Database
            .GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
            .Find(item => item.SessionId == issued.SessionId)
            .ToListAsync();
        Assert.Contains(audit, item => item.State is PrivateAccessSessionStartedAudit);
        Assert.Contains(audit, item => item.State is PrivateAccessSessionClosedAudit);
        Assert.All(audit, item => Assert.DoesNotContain(issued.Ticket, item.ToBson().ToJson()));
        // Session records follow the audit log's retention (Audit:RetentionDays, 365 by default).
        Assert.All(audit, item => Assert.Equal(TimeSpan.FromDays(365), item.ExpiresAtUtc - item.AtUtc));
        // Session issue, redemption, renewal and closure stay in the session audit only.
        Assert.Equal(tenantRecords, await Fixture.Database.TenantAuditRecords().CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task SessionAudit_ExpiresThroughTheProductionTtlIndex()
    {
        await Fixture.PrepareAsync();

        var expiryIndex
            = (await Fixture.Database
                .GetCollection<BsonDocument>(PrivateAccessAuditExpiryMigration.CollectionName)
                .Indexes
                .List()
                .ToListAsync()).Single(index => index["name"] == PrivateAccessAuditExpiryMigration.ExpiryIndexName);

        Assert.Equal(new BsonDocument("ExpiresAtUtc", 1), expiryIndex["key"].AsBsonDocument);
        Assert.Equal(0, expiryIndex["expireAfterSeconds"].ToInt32());
    }

    [Fact]
    public async Task NonCanonicalTicketCannotRedeemAnOtherwiseMatchingSession()
    {
        var grant = await CreateGrantAsync();
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        var malformedTicket = "pole_pa_" + new string('g', 64);
        var malformedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(malformedTicket)));
        var sessions = Fixture.Database.GetCollection<PrivateAccessSession>("PrivateAccessSessions");
        await sessions.UpdateOneAsync(
            item => item.Id == issued.SessionId,
            Builders<PrivateAccessSession>.Update.Set(item => item.Ticket.Hash, malformedHash));

        var outcome = await provider.GetRequiredService<RedeemPrivateAccessSession>()(malformedTicket);

        Assert.IsType<PrivateAccessTicketInvalid>(outcome.Value);
        var stored = await sessions.Find(item => item.Id == issued.SessionId).SingleAsync();
        Assert.IsType<PrivateAccessTicketPending>(stored.State);
    }

    [Fact]
    public async Task RedeemedSession_CannotReviveAfterAuthorizationExpires()
    {
        var grant = await CreateGrantAsync();
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(issued.Ticket)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);

        var collection = Fixture.Database.GetCollection<PrivateAccessSession>("PrivateAccessSessions");
        var current = await collection.Find(item => item.Id == issued.SessionId).SingleAsync();
        var redeemed = Assert.IsType<PrivateAccessTicketRedeemed>(current.State);
        await collection.ReplaceOneAsync(
            item => item.Id == issued.SessionId,
            current with
            {
                State = redeemed with
                {
                    LastAuthorizationExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1),
                },
                Revision = current.Revision + 1,
            });
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId)).Value);
    }

    [Fact]
    public async Task RedeemedSession_AllowsFirstChallengeDuringThirtySecondSetup()
    {
        var grant = await CreateGrantAsync();
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(issued.Ticket)).Value);
        var collection = Fixture.Database.GetCollection<PrivateAccessSession>("PrivateAccessSessions");
        var current = await collection.Find(item => item.Id == issued.SessionId).SingleAsync();
        var redeemed = Assert.IsType<PrivateAccessTicketRedeemed>(current.State);
        Assert.Null(redeemed.LastAuthorizationExpiresAtUtc);
        await collection.ReplaceOneAsync(
            item => item.Id == issued.SessionId,
            current with
            {
                State = redeemed with { RedeemedAtUtc = DateTime.UtcNow.AddSeconds(-20) },
                Revision = current.Revision + 1,
            });
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionStarted>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId)).Value);
    }

    [Fact]
    public async Task Renewal_ClosesWhenDeploymentBindingOrTargetAttestationChanges()
    {
        var grant = await CreateGrantAsync();
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(issued.Ticket)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionStarted>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId)).Value);

        deploymentRevision = 2;
        Assert.IsType<PrivateAccessBindingChanged>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);

        deploymentRevision = 1;
        var second = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(second.Ticket)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(second.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionStarted>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(second.SessionId)).Value);
        targetAttested = false;
        Assert.IsType<PrivateAccessDeploymentUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(second.SessionId)).Value);
    }

    /// <summary>
    ///     A grant is its own credential: the subject needs a membership, not a role in the resource's group. Losing a
    ///     group role keeps the session; losing the membership or the grant ends it at the next renewal.
    /// </summary>
    [Theory]
    [InlineData("membership")]
    [InlineData("grant")]
    public async Task Session_NeedsMembershipAndGrant_ButNoRoleInTheResourceGroup(string ended)
    {
        await SetSubjectRolesAsync(
        [
            new TenantMemberGroupRole(GroupId, TenantRole.Viewer),
            new TenantMemberGroupRole(OtherGroupId, TenantRole.Viewer),
        ]);
        var grant = await CreateGrantAsync();
        await SetSubjectRolesAsync([new TenantMemberGroupRole(OtherGroupId, TenantRole.Viewer)]);

        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(issued.Ticket)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionStarted>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId)).Value);

        if (ended == "membership")
            await Fixture.DbContext.Tenants.UpdateOneAsync(
                tenant => tenant.Id == TenantId,
                Builders<Tenant>.Update.PullFilter(tenant => tenant.Members, member => member.UserId == SubjectId));
        else
            await provider.GetRequiredService<RevokePrivateAccessGrant>()(
                TenantId,
                grant.Id,
                ActorId,
                new AuditUserActor(ActorId, "actor@example.com"));

        Assert.IsNotType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
    }

    /// <summary>The subject has joined again before the event arrives: only grants issued since then remain.</summary>
    [Fact]
    public async Task MembershipEnd_RevokesTheGrantsIssuedBeforeIt_Once()
    {
        var other = await CreateGrantAsync();
        var before = await CreateGrantAsync();
        var ended = new TenantMembershipEndedEvent(
            SubjectId,
            EventCore.Create(TenantId) with { OccurredOn = before.CreatedAtUtc.AddMilliseconds(1) });
        await Task.Delay(TimeSpan.FromMilliseconds(10));
        var since = await CreateGrantAsync();
        var consumer = new RevokeGrantsOnMembershipEndedConsumer(
            provider.GetRequiredService<RevokeGrantsOfEndedMembership>());

        await consumer.Handle(ended with { UserId = ActorId });
        await consumer.Handle(ended with { EventCore = ended.EventCore with { TenantId = OtherTenantId } });
        Assert.IsType<ActivePrivateAccessGrant>((await LoadGrantAsync(before.Id)).State);
        await consumer.Handle(ended);
        await consumer.Handle(ended);

        // Both grants are revoked together, and the resource they share is read once.
        Assert.Equal(1, resourceBatchReads);
        foreach (var grant in new[] { other, before })
        {
            var revoked = await LoadGrantAsync(grant.Id);
            Assert.Null(Assert.IsType<RevokedPrivateAccessGrant>(revoked.State).RevokedByUserId);
            Assert.Equal(grant.Revision + 1, revoked.Revision);
            Assert.IsNotType<PrivateAccessSessionIssued>(
                (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
            var record = Assert.Single(
                await Fixture.Database.AuditRecordsForAsync(TenantId, grant.Id),
                item => item.ActionId == "pole/private-access-grant.revoked");
            Assert.Equal(new SystemAuditActorRecord("pole/membership-end"), record.Actor);
            Assert.Equal(
                new AuditSubjectRecord(ResourceType.Value, ResourceId, "Redis", GroupId, null),
                record.Subjects[0]);
        }

        Assert.IsType<ActivePrivateAccessGrant>((await LoadGrantAsync(since.Id)).State);
        var events = await Fixture.DbContext
            .OutboxMessages
            .Find(message => message.EventType == "pole.private-access/v1/grant-revoked")
            .ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.All(events, message => Assert.Equal(TenantId, message.TenantId));
    }

    private Task<PrivateAccessGrant> LoadGrantAsync(string id) => Fixture.Database
        .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
        .Find(grant => grant.Id == id)
        .SingleAsync();

    private Task SetSubjectRolesAsync(ImmutableList<TenantMemberGroupRole> roles)
    {
        var subject = TenantFactory.CreateMember(TenantId, SubjectId, "subject@example.com", TenantRole.Viewer) with
        {
            Role = null,
            ResourceGroupRoles = roles,
        };
        return Fixture.DbContext.Tenants.UpdateOneAsync(
            tenant => tenant.Id == TenantId,
            Builders<Tenant>.Update.Set(
                tenant => tenant.Members,
                [TenantFactory.CreateMember(TenantId, ActorId, "actor@example.com", TenantRole.Admin), subject]));
    }

    [Fact]
    public async Task Cleanup_ClaimsBeforeReturningAndAcknowledgesAfterSessionClosure()
    {
        var grant = await CreateGrantAsync();
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        var loader = provider.GetRequiredService<LoadExpiredPrivateAccessSessionCleanupPage>();
        var expired = issued.ExpiresAtUtc.AddMinutes(1);
        var claimed = Assert.Single(await loader(expired, 10));
        Assert.Equal(issued.SessionId, claimed.SessionId);
        Assert.Equal("target", claimed.DeploymentTargetId);
        Assert.IsType<PrivateAccessSessionCleaning>(
            (await Fixture.Database
                .GetCollection<PrivateAccessSession>("PrivateAccessSessions")
                .Find(item => item.Id == issued.SessionId)
                .SingleAsync()).State);
        Assert.IsType<PrivateAccessTicketUsed>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(issued.Ticket)).Value);
        Assert.Equal(issued.SessionId, Assert.Single(await loader(expired, 10)).SessionId);
        Assert.IsType<PrivateAccessSessionCleaned>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionCleaned>()(issued.SessionId)).Value);
        Assert.Empty(await loader(expired, 10));
    }

    [Fact]
    public async Task Own_grant_list_reads_every_name_once_and_shows_the_id_of_an_unnamed_endpoint()
    {
        var first = await CreateGrantAsync();
        var second = await CreateGrantAsync();
        endpointCapability.DisplayName = " ";

        using var scope = provider.CreateScope();
        var outcome = await ActivatorUtilities.CreateInstance<ListPrivateAccessGrantsHandler>(scope.ServiceProvider)
            .HandleAsync(new ListPrivateAccessGrantsRequest(TenantId, new ClaimValue(SubjectId)));

        var grants = Assert.IsType<PrivateAccessGrantList>(outcome.Value).Items;
        Assert.Equal(new[] { first.Id, second.Id }.Order(), grants.Select(grant => grant.Id).Order());
        Assert.All(grants, grant => Assert.Equal(("Redis", "redis"), (grant.ResourceName, grant.EndpointName)));
        Assert.Equal((1, 1, 1), (resourceBatchReads, placementBatchReads, endpointCapability.BatchReads));
    }

    [Fact]
    public async Task GatewayDesiredState_TracksOnlyActiveGrantEndpoints()
    {
        var grant = await CreateGrantAsync();
        var second = PrivateAccessGrantFactory.Create(
            TenantId,
            grant.ResourceGroupId,
            ActorId,
            ResourceType.Value,
            ResourceId,
            DeploymentId,
            "redis",
            ActorId,
            DateTime.UtcNow,
            DateTime.UtcNow.AddHours(1));
        await Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants").InsertOneAsync(second);
        var load = provider.GetRequiredService<LoadPrivateAccessGatewayDesiredStates>();
        var desired = Assert.Single(await load());
        Assert.Equal(1, placementBatchReads);
        Assert.Equal(1, endpointCapability.BatchReads);
        Assert.Equal((TenantId, "target"), (desired.TenantId, desired.DeploymentTargetId));
        var endpoint = Assert.Single(desired.Endpoints);
        Assert.Equal(
            (DeploymentId, "redis", "namespace", "redis-service", 6379),
            (endpoint.ResourceDeploymentId, endpoint.EndpointId, endpoint.KubernetesNamespace, endpoint.ServiceName,
                endpoint.TargetPort));

        var grants = Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants");
        await grants.ReplaceOneAsync(item => item.Id == grant.Id, grant.Revoke(ActorId, DateTime.UtcNow));
        await grants.ReplaceOneAsync(item => item.Id == second.Id, second.Revoke(ActorId, DateTime.UtcNow));
        Assert.Empty(await load());
    }

    // Every applied deployment is verified periodically; the gateway and its sessions must survive that.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task GatewayDesiredState_FollowsWhetherTheDeploymentServesItsAppliedGeneration(
        bool serves,
        int expectedGateways)
    {
        await CreateGrantAsync();
        runtimePlacementStatus = ResourceDeploymentStatus.Reconciling;
        runtimePlacementServes = serves;

        var desired = await provider.GetRequiredService<LoadPrivateAccessGatewayDesiredStates>()();

        Assert.Equal(expectedGateways, desired.Count);
    }

    [Fact]
    public async Task GatewayRegistration_FencesRotationAndRevocationByGeneration()
    {
        const string targetId = "66a000000000000000000006";
        var gatewayId = PrivateAccessGatewayIds.StableId(TenantId, targetId);
        var identity = new PrivateAccessGatewayIdentity(TenantId, targetId, gatewayId, 1, 1);
        var endpoint = new PrivateAccessGatewayEndpointSnapshot(
            "redis",
            "cell",
            DeploymentId,
            "namespace",
            "redis-service",
            6379,
            6379);
        var expiry = DateTime.UnixEpoch.AddDays(30000);
        var save = provider.GetRequiredService<SavePrivateAccessGatewayRegistration>();
        var load = provider.GetRequiredService<LoadPrivateAccessGatewayRegistrations>();
        var resolve = provider.GetRequiredService<ResolvePrivateAccessGatewayIdentity>();
        var remove = provider.GetRequiredService<RemovePrivateAccessGatewayRegistration>();
        var oldPin = new string('a', 64);
        var newPin = new string('b', 64);

        Assert.True(
            await save(
                new SavePrivateAccessGatewayRegistrationRequest(
                    Identity: identity,
                    CertificateSha256Pin: oldPin,
                    CertificateNotAfterUtc: expiry,
                    Endpoints: [endpoint])));
        Assert.True(
            await save(
                new SavePrivateAccessGatewayRegistrationRequest(
                    Identity: identity,
                    CertificateSha256Pin: oldPin,
                    CertificateNotAfterUtc: expiry,
                    Endpoints: [endpoint])));
        Assert.Equal(identity, await resolve(oldPin));
        Assert.Equal(endpoint, Assert.Single(Assert.Single(await load()).Endpoints));

        var rotated = identity with { Generation = 2, Revision = 2 };
        Assert.True(
            await save(
                new SavePrivateAccessGatewayRegistrationRequest(
                    Identity: rotated,
                    CertificateSha256Pin: newPin,
                    CertificateNotAfterUtc: expiry,
                    Endpoints: [endpoint])));
        Assert.Null(await resolve(oldPin));
        Assert.Equal(rotated, await resolve(newPin));
        Assert.False(await remove(identity));
        Assert.True(await remove(rotated));
        Assert.Empty(await load());
    }

    [Fact]
    public async Task BrokerOwnership_FencesConcurrentClaimsExpiryAndGatewayRotation()
    {
        const string targetId = "66a000000000000000000006";
        var gatewayId = PrivateAccessGatewayIds.StableId(TenantId, targetId);
        var gateway = new PrivateAccessGatewayIdentity(TenantId, targetId, gatewayId, 1, 1);
        var endpoint = new PrivateAccessGatewayEndpointSnapshot(
            "redis",
            "cell",
            DeploymentId,
            "namespace",
            "redis-service",
            6379,
            6379);
        var save = provider.GetRequiredService<SavePrivateAccessGatewayRegistration>();
        var claim = provider.GetRequiredService<ClaimPrivateAccessBrokerOwner>();
        var renew = provider.GetRequiredService<RenewPrivateAccessBrokerOwner>();
        var release = provider.GetRequiredService<ReleasePrivateAccessBrokerOwner>();
        var load = provider.GetRequiredService<LoadPrivateAccessBrokerOwner>();
        var remove = provider.GetRequiredService<RemovePrivateAccessGatewayRegistration>();
        var pin = new string('a', 64);
        var expiry = DateTime.UnixEpoch.AddDays(30000);
        Assert.True(
            await save(
                new SavePrivateAccessGatewayRegistrationRequest(
                    Identity: gateway,
                    CertificateSha256Pin: pin,
                    CertificateNotAfterUtc: expiry,
                    Endpoints: [endpoint])));

        var attempts = await Task.WhenAll(
            Enumerable.Range(0, 8)
                .Select(index => claim(
                    new ClaimPrivateAccessBrokerOwnerRequest(
                        Gateway: gateway,
                        InstanceId: $"replica-{index}",
                        InternalOrigin: $"https://replica-{index}.internal:9445"))));
        var first = Assert.Single(attempts.Select(result => result.Value).OfType<PrivateAccessBrokerOwnerLease>());
        Assert.Equal(7, attempts.Count(result => result.Value is PrivateAccessBrokerOwnerBusy));
        var loaded = Assert.IsType<PrivateAccessBrokerOwnerLease>(await load(TenantId, targetId));
        Assert.Equal(first.Gateway, loaded.Gateway);
        Assert.Equal(first.InstanceId, loaded.InstanceId);
        Assert.Equal(first.Epoch, loaded.Epoch);
        Assert.InRange(Math.Abs((loaded.ExpiresAtUtc - first.ExpiresAtUtc).TotalMilliseconds), 0, 1);
        Assert.True(await renew(first));
        var afterHeartbeat = Assert.IsType<PrivateAccessBrokerOwnerLease>(await load(TenantId, targetId));
        Assert.Equal(first.Epoch, afterHeartbeat.Epoch);
        Assert.Equal(first.InstanceId, afterHeartbeat.InstanceId);
        Assert.Equal(first.InternalOrigin, afterHeartbeat.InternalOrigin);
        Assert.IsType<PrivateAccessBrokerOwnerBusy>(
            (await claim(
                new ClaimPrivateAccessBrokerOwnerRequest(
                    Gateway: gateway,
                    InstanceId: "other",
                    InternalOrigin: "https://other.internal:9445"))).Value);

        var owners = Fixture.Database.GetCollection<PrivateAccessBrokerOwner>("PrivateAccessBrokerOwners");
        await owners.UpdateOneAsync(
            item => item.Id == gatewayId,
            Builders<PrivateAccessBrokerOwner>.Update.Set(
                item => item.LeaseExpiresAtUtc,
                DateTime.UtcNow.AddSeconds(-1)));
        Assert.False(await renew(first));
        var recovered = Assert.IsType<PrivateAccessBrokerOwnerLease>(
            (await claim(
                new ClaimPrivateAccessBrokerOwnerRequest(
                    Gateway: gateway,
                    InstanceId: "replacement",
                    InternalOrigin: "https://replacement.internal:9445"))).Value);
        Assert.Equal(first.Epoch + 1, recovered.Epoch);
        await release(first);
        Assert.Equal(recovered.Epoch, (await load(TenantId, targetId))?.Epoch);

        var rotated = gateway with { Generation = 2, Revision = 2 };
        Assert.True(
            await save(
                new SavePrivateAccessGatewayRegistrationRequest(
                    Identity: rotated,
                    CertificateSha256Pin: new string('b', 64),
                    CertificateNotAfterUtc: expiry,
                    Endpoints: [endpoint])));
        Assert.False(await renew(recovered));
        Assert.Null(await load(TenantId, targetId));
        Assert.IsType<PrivateAccessBrokerGatewayUnavailable>(
            (await claim(
                new ClaimPrivateAccessBrokerOwnerRequest(
                    Gateway: gateway,
                    InstanceId: "stale",
                    InternalOrigin: "https://stale.internal:9445"))).Value);
        var current = Assert.IsType<PrivateAccessBrokerOwnerLease>(
            (await claim(
                new ClaimPrivateAccessBrokerOwnerRequest(
                    Gateway: rotated,
                    InstanceId: "replacement",
                    InternalOrigin: "https://replacement.internal:9445"))).Value);
        Assert.True(current.Epoch > recovered.Epoch);
        Assert.True(await remove(rotated));
        Assert.Null(await load(TenantId, targetId));
        Assert.False(await renew(current));
        Assert.True(
            await save(
                new SavePrivateAccessGatewayRegistrationRequest(
                    Identity: gateway,
                    CertificateSha256Pin: new string('c', 64),
                    CertificateNotAfterUtc: expiry,
                    Endpoints: [endpoint])));
        var recreated = Assert.IsType<PrivateAccessBrokerOwnerLease>(
            (await claim(
                new ClaimPrivateAccessBrokerOwnerRequest(
                    Gateway: gateway,
                    InstanceId: "replacement",
                    InternalOrigin: "https://replacement.internal:9445"))).Value);
        Assert.True(recreated.Epoch > current.Epoch);
        await release(current);
        Assert.Equal(recreated.Epoch, (await load(TenantId, targetId))?.Epoch);
    }

    [Fact]
    public async Task Cleanup_UnacknowledgedPageRotatesToNextEligibleSession()
    {
        var grant = await CreateGrantAsync();
        var issue = provider.GetRequiredService<IssuePrivateAccessSession>();
        var firstSession = Assert.IsType<PrivateAccessSessionIssued>(
            (await issue(TenantId, grant.Id, SubjectId)).Value);
        var secondSession = Assert.IsType<PrivateAccessSessionIssued>(
            (await issue(TenantId, grant.Id, SubjectId)).Value);
        var loader = provider.GetRequiredService<LoadExpiredPrivateAccessSessionCleanupPage>();
        var now = firstSession.ExpiresAtUtc.AddMinutes(1);

        var firstPage = Assert.Single(await loader(now, 1));
        var secondPage = Assert.Single(await loader(now, 1));
        Assert.NotEqual(firstPage.SessionId, secondPage.SessionId);
        Assert.Equal(
            new[] { firstSession.SessionId, secondSession.SessionId }.Order(),
            new[] { firstPage.SessionId, secondPage.SessionId }.Order());

        var thirdPage = Assert.Single(await loader(now, 1));
        Assert.Equal(firstPage.SessionId, thirdPage.SessionId);
        var claimed = await Fixture.Database
            .GetCollection<PrivateAccessSession>("PrivateAccessSessions")
            .Find(item => item.Id == firstPage.SessionId)
            .SingleAsync();
        Assert.IsType<PrivateAccessSessionCleaning>(claimed.State);
        Assert.True(claimed.CleanupLastAttemptAtUtc > now);
    }

    [Fact]
    public async Task SessionIssueDenial_WritesMetadataAuditWithoutSessionOrTicket()
    {
        var grant = await CreateGrantAsync();
        var denied = await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, ActorId);
        Assert.IsType<PrivateAccessSessionSubjectMismatch>(denied.Value);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessSession>("PrivateAccessSessions")
                .CountDocumentsAsync(Builders<PrivateAccessSession>.Filter.Empty));
        var audit = await Fixture.Database
            .GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
            .Find(item => item.GrantId == grant.Id)
            .ToListAsync();
        Assert.Contains(
            audit,
            item => item.State is PrivateAccessSessionIssueDeniedAudit
            {
                Reason: PrivateAccessAuditReason.SubjectMismatch,
            });
        Assert.All(audit, item => Assert.Null(item.SessionId));
        Assert.Equal(
            1,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty));
    }

    [Fact]
    public async Task Cleanup_DoesNotClaimFreshActiveLease_AndExpiredLeaseCannotRevive()
    {
        var grant = await CreateGrantAsync();
        var issued = Assert.IsType<PrivateAccessSessionIssued>(
            (await provider.GetRequiredService<IssuePrivateAccessSession>()(TenantId, grant.Id, SubjectId)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RedeemPrivateAccessSession>()(issued.Ticket)).Value);
        Assert.IsType<PrivateAccessLeaseSnapshot>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.IsType<PrivateAccessSessionStarted>(
            (await provider.GetRequiredService<MarkPrivateAccessSessionStarted>()(issued.SessionId)).Value);
        var loader = provider.GetRequiredService<LoadExpiredPrivateAccessSessionCleanupPage>();
        Assert.Empty(await loader(DateTime.UtcNow, 10));

        var collection = Fixture.Database.GetCollection<PrivateAccessSession>("PrivateAccessSessions");
        var current = await collection.Find(item => item.Id == issued.SessionId).SingleAsync();
        var active = Assert.IsType<PrivateAccessSessionActive>(current.State);
        await collection.ReplaceOneAsync(
            item => item.Id == issued.SessionId,
            current with
            {
                State = active with { LastLeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-31) },
                Revision = current.Revision + 1,
            });
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
        Assert.Equal(issued.SessionId, Assert.Single(await loader(DateTime.UtcNow, 10)).SessionId);
        Assert.IsType<PrivateAccessSessionUnavailable>(
            (await provider.GetRequiredService<RenewPrivateAccessSession>()(issued.SessionId)).Value);
    }

    private async Task<PrivateAccessGrant> CreateGrantAsync() => Assert.IsType<PrivateAccessGrant>(
        (await provider.GetRequiredService<PersistPrivateAccessGrant>()(Command())).Value);

    private static CreatePrivateAccessGrantCommand Command() => new(
        TenantId,
        ActorId,
        SubjectId,
        ResourceType,
        ResourceId,
        DeploymentId,
        "redis",
        DateTime.UtcNow.AddHours(1),
        new AuditUserActor(ActorId, "actor@example.com"));

    private sealed class EndpointCapability : IResourceConnectionDestinationCapability
    {
        public int BatchReads { get; private set; }

        public string DisplayName { get; set; } = "Redis";

        public ResourceTypeId ResourceType => GrantPersistenceTests.ResourceType;

        public Task<LoadResourceConnectionEndpointsOutcome> LoadAsync(
            LoadResourceConnectionDestinationRequest request,
            IClientSessionHandle session,
            CancellationToken cancellationToken = default)
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<LoadResourceConnectionEndpointsOutcome>(
                new ResourceConnectionEndpointsFound(
                    ImmutableList.Create(
                        new ResourceConnectionEndpoint(
                            "redis",
                            "redis-service",
                            NetworkPort.Create(6379),
                            NetworkPort.Create(6379)))));
        }

        public Task<IReadOnlyDictionary<string, ResourceConnectionEndpointsFound>> LoadAvailableAsync(
            string tenantId,
            IReadOnlyCollection<string> resourceIds,
            CancellationToken cancellationToken = default)
        {
            BatchReads++;
            return Task.FromResult<IReadOnlyDictionary<string, ResourceConnectionEndpointsFound>>(
                resourceIds.ToDictionary(
                    id => id,
                    id => new ResourceConnectionEndpointsFound(
                        ImmutableList.Create(
                            new ResourceConnectionEndpoint(
                                "redis",
                                "redis-service",
                                NetworkPort.Create(6379),
                                NetworkPort.Create(6379))
                            {
                                DisplayName = DisplayName,
                            }))));
        }
    }
}
