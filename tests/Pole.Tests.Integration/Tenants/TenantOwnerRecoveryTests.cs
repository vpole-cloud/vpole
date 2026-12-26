// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using Microsoft.Extensions.DependencyInjection;
using Pole.Encryption;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Endpoints;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

/// <summary>
///     The platform Owner recovery operation: it promotes a current member or invites a new Owner, replacing a
///     pending invitation for the email, never removes or demotes anyone, gives the administrator no membership
///     and is recorded in both audit logs.
/// </summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class TenantOwnerRecoveryTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string OwnerRecovered = "pole/tenant.owner-recovered";
    private const string Reason = "Support ticket 4711: the only Owner left the company";

    private string AdministratorId => "platform-admin-" + TestScope.UniqueSuffix;
    private string AdministratorEmail => "platform-admin-" + TestScope.UniqueSuffix + "@example.test";
    private string Path => $"/api/v1/platform/tenants/{Data.TenantId}/owner-recovery";

    [Fact]
    public async Task A_current_member_is_promoted_and_recorded_in_both_logs_with_the_reason()
    {
        var group = new TenantMemberGroupRole(ObjectId.GenerateNewId().ToString(), TenantRole.Admin);
        var member = await AddMemberAsync(
            "recover-" + TestScope.UniqueSuffix + "@example.test",
            TenantRole.Member,
            group);
        ActAsPlatformAdministrator();

        using var response = await Client.PostAsJsonAsync(
            Path,
            new RecoverTenantOwnerBody("  " + member.Email.ToUpperInvariant() + " ", "  " + Reason + "  "));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recovery = (await response.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal(TenantOwnerRecoveryResult.Promoted, recovery.Result);
        Assert.Equal(member.Id, recovery.MemberId);
        Assert.Null(recovery.InvitationId);
        var tenant = await LoadTenantAsync();
        AssertPromoted(tenant, member);
        Assert.Equal(TenantRole.Owner, tenant.Members.Single(item => item.UserId == Data.UserId).Role);
        Assert.Equal(2, tenant.Members.Count);
        Assert.DoesNotContain(tenant.Members, item => item.UserId == AdministratorId);
        var membershipHints = await Fixture.DbContext
            .OutboxMessages
            .Find(message => message.EventType == "pole.tenants/v1/membership-changed" &&
                message.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.Contains(membershipHints, message => message.PayloadJson.Contains(member.UserId));

        var platform = Assert.Single(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, member.Id));
        var tenantRecord = Assert.Single(await TenantRecordsAsync(member.Id));
        var actor = new UserAuditActorRecord(AdministratorId, AdministratorEmail);
        Assert.Equal(actor, platform.Actor);
        Assert.Equal(actor, tenantRecord.Actor);
        Assert.Equal(AuditRecordVisibility.Administrators, tenantRecord.Visibility);
        Assert.Equal(platform.CorrelationId, tenantRecord.CorrelationId);
        Assert.Equal(
            [("pole/tenant", Data.TenantId), ("pole/tenant-member", member.Id)],
            platform.Subjects.Select(subject => (subject.Type, subject.Id)));
        Assert.Equal(
            platform.Subjects.Select(subject => subject.Id),
            tenantRecord.Subjects.Select(subject => subject.Id));
        Assert.Equal(
            [
                new AuditChangeRecord("role", new AuditChangeValuesRecord("Member", "Owner")),
                new AuditChangeRecord("reason", new AuditChangeValuesRecord(null, Reason)),
            ],
            platform.Changes);
        Assert.Equal(platform.Changes, tenantRecord.Changes);

        using var repeated = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(member.Email, Reason));

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        var unchanged = (await repeated.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal(TenantOwnerRecoveryResult.AlreadyOwner, unchanged.Result);
        // Only the platform log records the repeated request, with its reason and no role change.
        var platformRecords = await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, member.Id);
        Assert.Equal(2, platformRecords.Count);
        Assert.Equal(
            [("pole/tenant", Data.TenantId), ("pole/tenant-member", member.Id)],
            platformRecords[1].Subjects.Select(subject => (subject.Type, subject.Id)));
        Assert.Equal(
            [new AuditChangeRecord("reason", new AuditChangeValuesRecord(null, Reason))],
            platformRecords[1].Changes);
        Assert.Single(await TenantRecordsAsync(member.Id));
        Assert.Equal(TenantRole.Owner, (await LoadTenantAsync()).Members.Single(item => item.Id == member.Id).Role);
    }

    [Fact]
    public async Task A_non_member_receives_an_owner_invitation_that_only_acceptance_turns_into_membership()
    {
        var email = "new-owner-" + TestScope.UniqueSuffix + "@example.test";
        var membersBefore = (await LoadTenantAsync()).Members;
        ActAsPlatformAdministrator();

        using var response = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(email, Reason));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recovery = (await response.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal(TenantOwnerRecoveryResult.Invited, recovery.Result);
        Assert.False(recovery.ReplacedInvitation);
        Assert.Null(recovery.MemberId);
        var invitation = await Invitations.Find(item => item.Id == recovery.InvitationId).SingleAsync();
        Assert.Equal(
            (Data.TenantId, email, TenantRole.Owner, AdministratorId, TenantInvitationIssuerKind.PlatformRecovery,
                TenantInvitationStatus.Pending),
            (invitation.TenantId, invitation.Email, invitation.Role, invitation.IssuerId, invitation.IssuerKind,
                invitation.Status));
        Assert.Equal(invitation.ExpiresAtUtc, recovery.InvitationExpiresAtUtc!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(membersBefore, (await LoadTenantAsync()).Members);
        Assert.Equal(
            1,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(message =>
                message.EventType == "pole.tenants/v1/invitation-delivery-requested" &&
                message.TenantId == Data.TenantId));
        var platform = Assert.Single(
            await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, invitation.Id));
        var tenantRecord = Assert.Single(await TenantRecordsAsync(invitation.Id));
        Assert.Equal(
            [("pole/tenant", Data.TenantId), ("pole/tenant-invitation", invitation.Id)],
            platform.Subjects.Select(subject => (subject.Type, subject.Id)));
        Assert.Equal(
            [
                new AuditChangeRecord("role", new AuditChangeValuesRecord(null, "Owner")),
                new AuditChangeRecord("reason", new AuditChangeValuesRecord(null, Reason)),
            ],
            platform.Changes);
        Assert.Equal(platform.Changes, tenantRecord.Changes);
        Assert.DoesNotContain(await DeliveryTokenAsync(invitation), tenantRecord.ToBsonDocument().ToJson());

        var recipient = "recipient-" + TestScope.UniqueSuffix;
        ActAs(recipient, email);
        Client.DefaultRequestHeaders.Add("X-Test-Email-Verified", "true");
        using var accepted = await Client.PostAsJsonAsync(
            "/api/v1/tenant-invitations/accept",
            new InvitationTokenBody(await DeliveryTokenAsync(invitation)));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var tenant = await LoadTenantAsync();
        Assert.Equal(TenantRole.Owner, tenant.Members.Single(item => item.UserId == recipient).Role);
        Assert.Equal(TenantRole.Owner, tenant.Members.Single(item => item.UserId == Data.UserId).Role);
        Assert.DoesNotContain(tenant.Members, item => item.UserId == AdministratorId);
    }

    [Fact]
    public async Task A_pending_member_invitation_is_replaced_so_only_the_new_owner_link_works()
    {
        var email = "pending-" + TestScope.UniqueSuffix + "@example.test";
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("replaced-group"));
        var previous = await InviteAsOwnerAsync(email, null, new TenantMemberGroupRoleDto(group.Id, TenantRole.Admin));
        var previousToken = await DeliveryTokenAsync(previous);
        ActAsPlatformAdministrator();

        using var response = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(email, Reason));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recovery = (await response.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal(
            (TenantOwnerRecoveryResult.Invited, true, previous.Id),
            (recovery.Result, recovery.ReplacedInvitation, recovery.InvitationId));
        var current = await Invitations.Find(item => item.Id == previous.Id).SingleAsync();
        Assert.Equal(
            (TenantRole.Owner, AdministratorId, TenantInvitationIssuerKind.PlatformRecovery,
                TenantInvitationStatus.Pending, previous.Revision + 1),
            (current.Role, current.IssuerId, current.IssuerKind, current.Status, current.Revision));
        Assert.NotEqual(previous.TokenHash, current.TokenHash);
        Assert.True(current.ExpiresAtUtc >= previous.ExpiresAtUtc);
        Assert.Equal(current.ExpiresAtUtc, recovery.InvitationExpiresAtUtc!.Value, TimeSpan.FromMilliseconds(1));
        var currentToken = await DeliveryTokenAsync(current);
        var deliveries = await Fixture.DbContext
            .OutboxMessages
            .Find(message => message.EventType == "pole.tenants/v1/invitation-delivery-requested" &&
                message.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(
            deliveries,
            message =>
            {
                Assert.DoesNotContain(previousToken, message.PayloadJson);
                Assert.DoesNotContain(currentToken, message.PayloadJson);
            });

        var platform = Assert.Single(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, current.Id));
        var tenantRecord = Assert.Single(await TenantRecordsAsync(current.Id));
        Assert.Equal(
            [
                new AuditChangeRecord("role", new AuditChangeValuesRecord(null, "Owner")),
                new AuditChangeRecord("resourceGroupRoles", new AuditChangeValuesRecord($"{group.Id}: Admin", null)),
                new AuditChangeRecord("reason", new AuditChangeValuesRecord(null, Reason)),
                new AuditChangeRecord("invitation", new AuditChangeValuesRecord("Pending", "Replaced")),
            ],
            platform.Changes);
        Assert.Equal(platform.Changes, tenantRecord.Changes);
        foreach (var record in new[] { platform.ToBsonDocument().ToJson(), tenantRecord.ToBsonDocument().ToJson() })
        {
            Assert.DoesNotContain(previousToken, record);
            Assert.DoesNotContain(currentToken, record);
        }

        var recipient = "recipient-" + TestScope.UniqueSuffix;
        ActAs(recipient, email);
        Client.DefaultRequestHeaders.Add("X-Test-Email-Verified", "true");
        using var stale = await Client.PostAsJsonAsync(
            "/api/v1/tenant-invitations/accept",
            new InvitationTokenBody(previousToken));
        Assert.NotEqual(HttpStatusCode.OK, stale.StatusCode);
        Assert.DoesNotContain((await LoadTenantAsync()).Members, item => item.UserId == recipient);

        using var accepted = await Client.PostAsJsonAsync(
            "/api/v1/tenant-invitations/accept",
            new InvitationTokenBody(currentToken));

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(TenantRole.Owner, (await LoadTenantAsync()).Members.Single(item => item.UserId == recipient).Role);
    }

    [Theory]
    [InlineData(TenantInvitationStatus.Pending)]
    [InlineData(TenantInvitationStatus.Revoked)]
    public async Task An_expired_or_revoked_invitation_is_not_replaced_but_reissued(TenantInvitationStatus status)
    {
        var email = "stale-" + TestScope.UniqueSuffix + "@example.test";
        var previous = await InviteAsOwnerAsync(email, TenantRole.Viewer);
        // A pending invitation past its expiry is as unusable as a revoked one.
        await Invitations.UpdateOneAsync(
            item => item.Id == previous.Id,
            status == TenantInvitationStatus.Pending
                ? Builders<TenantInvitation>.Update.Set(item => item.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1))
                : Builders<TenantInvitation>.Update.Set(item => item.Status, status));
        ActAsPlatformAdministrator();

        using var response = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(email, Reason));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recovery = (await response.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal((TenantOwnerRecoveryResult.Invited, false), (recovery.Result, recovery.ReplacedInvitation));
        var current = await Invitations.Find(item => item.Id == previous.Id).SingleAsync();
        Assert.Equal(
            (TenantRole.Owner, TenantInvitationStatus.Pending, previous.Revision + 1),
            (current.Role, current.Status, current.Revision));
        Assert.True(current.ExpiresAtUtc > DateTime.UtcNow);
        var platform = Assert.Single(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, current.Id));
        Assert.Equal(
            [
                new AuditChangeRecord("role", new AuditChangeValuesRecord(null, "Owner")),
                new AuditChangeRecord("reason", new AuditChangeValuesRecord(null, Reason)),
            ],
            platform.Changes);
    }

    [Fact]
    public async Task Promoting_a_matching_member_takes_precedence_over_a_pending_invitation()
    {
        var email = "both-" + TestScope.UniqueSuffix + "@example.test";
        var invitation = await InviteAsOwnerAsync(email, TenantRole.Viewer);
        var member = await AddMemberAsync(email, TenantRole.Viewer);
        ActAsPlatformAdministrator();

        using var response = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(email, Reason));

        var recovery = (await response.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal(
            (TenantOwnerRecoveryResult.Promoted, member.Id, false),
            (recovery.Result, recovery.MemberId, recovery.ReplacedInvitation));
        Assert.Equal(TenantRole.Owner, (await LoadTenantAsync()).Members.Single(item => item.Id == member.Id).Role);
        var unchanged = await Invitations.Find(item => item.Id == invitation.Id).SingleAsync();
        Assert.Equal(
            (invitation.Revision, invitation.TokenHash, TenantRole.Viewer),
            (unchanged.Revision, unchanged.TokenHash, unchanged.Role));
    }

    [Fact]
    public async Task A_member_under_an_older_email_becomes_owner_by_accepting_a_recovery_invitation()
    {
        var group = new TenantMemberGroupRole(ObjectId.GenerateNewId().ToString(), TenantRole.Admin);
        var member = await AddMemberAsync(
            "stale-" + TestScope.UniqueSuffix + "@example.test",
            TenantRole.Member,
            group);
        var current = "current-" + TestScope.UniqueSuffix + "@example.test";
        ActAsPlatformAdministrator();
        using var recovered = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(current, Reason));
        var recovery = (await recovered.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        Assert.Equal(TenantOwnerRecoveryResult.Invited, recovery.Result);
        var invitation = await Invitations.Find(item => item.Id == recovery.InvitationId).SingleAsync();

        using var accepted = await AcceptAsync(member.UserId, current, invitation);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var tenant = await LoadTenantAsync();
        AssertPromoted(tenant, member);
        Assert.Single(tenant.Members, item => item.UserId == member.UserId);
        Assert.Equal(TenantRole.Owner, tenant.Members.Single(item => item.UserId == Data.UserId).Role);
        Assert.Equal(
            TenantInvitationStatus.Accepted,
            (await Invitations.Find(item => item.Id == invitation.Id).SingleAsync()).Status);
        var membershipHints = await Fixture.DbContext
            .OutboxMessages
            .Find(message => message.EventType == "pole.tenants/v1/membership-changed" &&
                message.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.Contains(membershipHints, message => message.PayloadJson.Contains(member.UserId));
        var acceptance = Assert.Single(await AcceptanceRecordsAsync(invitation.Id));
        Assert.Equal(
            [new AuditChangeRecord("role", new AuditChangeValuesRecord("Member", "Owner"))],
            acceptance.Changes);
    }

    [Fact]
    public async Task A_member_invitation_accepted_by_an_existing_member_keeps_their_role()
    {
        var member = await AddMemberAsync("older-" + TestScope.UniqueSuffix + "@example.test", TenantRole.Member);
        var current = "newer-" + TestScope.UniqueSuffix + "@example.test";
        var invitation = await InviteAsOwnerAsync(current, TenantRole.Admin);

        using var accepted = await AcceptAsync(member.UserId, current, invitation);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(TenantRole.Member, (await LoadTenantAsync()).Members.Single(item => item.Id == member.Id).Role);
        Assert.Empty(Assert.Single(await AcceptanceRecordsAsync(invitation.Id)).Changes);
    }

    [Theory]
    [InlineData("{0}")]
    [InlineData("  {0}  ")]
    [InlineData("{1}")]
    public async Task The_administrators_own_email_is_rejected_and_records_nothing(string format)
    {
        ActAsPlatformAdministrator();
        var email = string.Format(format, AdministratorEmail, AdministratorEmail.ToUpperInvariant());
        var outbox = await TenantOutboxCountAsync();

        using var response = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(email, Reason));

        await AssertSelfTargetRejectedAsync(response, outbox);
    }

    [Fact]
    public async Task The_administrators_stored_member_email_is_rejected_and_records_nothing()
    {
        // The administrator is a Viewer of the tenant under an older address than their current token's.
        var stored = "admin-old-" + TestScope.UniqueSuffix + "@example.test";
        var membership = TenantFactory.CreateMember(Data.TenantId, AdministratorId, stored, TenantRole.Viewer);
        await Fixture.DbContext.Tenants.UpdateOneAsync(
            item => item.Id == Data.TenantId,
            Builders<Tenant>.Update.Push(item => item.Members, membership));
        ActAsPlatformAdministrator();
        var outbox = await TenantOutboxCountAsync();

        using var response = await Client.PostAsJsonAsync(
            Path,
            new RecoverTenantOwnerBody(" " + stored.ToUpperInvariant(), Reason));

        await AssertSelfTargetRejectedAsync(response, outbox);
        Assert.Equal(
            TenantRole.Viewer,
            (await LoadTenantAsync()).Members.Single(item => item.UserId == AdministratorId).Role);
    }

    [Fact]
    public async Task A_tenant_owner_can_revoke_a_recovery_invitation()
    {
        ActAsPlatformAdministrator();
        using var response = await Client.PostAsJsonAsync(
            Path,
            new RecoverTenantOwnerBody("revoked-" + TestScope.UniqueSuffix + "@example.test", Reason));
        var recovery = (await response.Content.ReadFromJsonAsync<TenantOwnerRecoveryDto>())!;
        var invitation = await Invitations.Find(item => item.Id == recovery.InvitationId).SingleAsync();

        ActAs(Data.UserId, Data.UserEmail);
        using var revoked = await Client.PostAsJsonAsync(
            $"/api/v1/tenants/{Data.TenantId}/invitations/{invitation.Id}/revoke",
            new InvitationRevisionBody(invitation.Revision));

        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(
            TenantInvitationStatus.Revoked,
            (await Invitations.Find(item => item.Id == invitation.Id).SingleAsync()).Status);
    }

    [Theory]
    [InlineData("owner@example.test", null)]
    [InlineData("owner@example.test", "")]
    [InlineData("owner@example.test", "   ")]
    [InlineData("owner@example.test", "line one\nline two")]
    [InlineData("not-an-email", Reason)]
    [InlineData("", Reason)]
    public async Task An_invalid_email_or_reason_is_rejected_and_records_nothing(string email, string? reason)
    {
        ActAsPlatformAdministrator();

        using var response = await Client.PostAsJsonAsync(Path, new { email, reason });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, Data.TenantId));
        Assert.Equal(0, await Invitations.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
    }

    [Fact]
    public async Task A_reason_longer_than_the_limit_is_rejected()
    {
        ActAsPlatformAdministrator();

        using var tooLong = await Client.PostAsJsonAsync(
            Path,
            new RecoverTenantOwnerBody("owner@example.test", new string('r', 501)));
        using var padded = await Client.PostAsJsonAsync(
            Path,
            new RecoverTenantOwnerBody("owner@example.test", "  " + new string('r', 500) + "  "));

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, padded.StatusCode);
    }

    [Fact]
    public async Task A_tenant_owner_without_the_platform_role_is_forbidden()
    {
        var member = await AddMemberAsync("member-" + TestScope.UniqueSuffix + "@example.test", TenantRole.Member);

        using var response = await Client.PostAsJsonAsync(Path, new RecoverTenantOwnerBody(member.Email, Reason));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(TenantRole.Member, (await LoadTenantAsync()).Members.Single(item => item.Id == member.Id).Role);
        Assert.Empty(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, Data.TenantId));
    }

    [Fact]
    public async Task An_unknown_tenant_is_not_found_and_records_nothing()
    {
        ActAsPlatformAdministrator();
        var unknown = ObjectId.GenerateNewId().ToString();

        using var response = await Client.PostAsJsonAsync(
            $"/api/v1/platform/tenants/{unknown}/owner-recovery",
            new RecoverTenantOwnerBody("owner@example.test", Reason));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("tenants.not-found", await response.Content.ReadAsStringAsync());
        Assert.Empty(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, unknown));
        Assert.Equal(0, await Invitations.CountDocumentsAsync(item => item.TenantId == unknown));
    }

    [Fact]
    public async Task Recovery_gives_the_administrator_no_access_to_the_tenant()
    {
        ActAsPlatformAdministrator();
        using var recovered = await Client.PostAsJsonAsync(
            Path,
            new RecoverTenantOwnerBody("someone-" + TestScope.UniqueSuffix + "@example.test", Reason));
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);

        using var members = await Client.GetAsync($"/api/v1/tenants/{Data.TenantId}/members");
        using var invitations = await Client.GetAsync($"/api/v1/tenants/{Data.TenantId}/invitations");

        Assert.Equal(HttpStatusCode.Forbidden, members.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, invitations.StatusCode);
    }

    private Task<long> TenantOutboxCountAsync() =>
        Fixture.DbContext.OutboxMessages.CountDocumentsAsync(message => message.TenantId == Data.TenantId);

    private async Task AssertSelfTargetRejectedAsync(HttpResponseMessage response, long outboxBefore)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("tenants.owner-recovery.self-target", await response.Content.ReadAsStringAsync());
        Assert.Empty(await Fixture.Database.PlatformAuditRecordsForAsync(OwnerRecovered, Data.TenantId));
        Assert.Empty(
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, Data.TenantId)).Where(record =>
                record.ActionId == OwnerRecovered));
        Assert.Equal(0, await Invitations.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.Equal(outboxBefore, await TenantOutboxCountAsync());
    }

    private IMongoCollection<TenantInvitation> Invitations =>
        Fixture.Database.GetCollection<TenantInvitation>("TenantInvitations");

    private void ActAsPlatformAdministrator()
    {
        ActAs(AdministratorId, AdministratorEmail);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
    }

    private void ActAs(string userId, string email)
    {
        Client.DefaultRequestHeaders.Remove("X-Test-Platform-Admin");
        Client.DefaultRequestHeaders.Remove(TestAuthenticationHandler.UserHeader);
        Client.DefaultRequestHeaders.Remove(TestAuthenticationHandler.EmailHeader);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, userId);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.EmailHeader, email);
    }

    /// <summary>Recovery adds the Owner role; the roles in single groups stay.</summary>
    private static void AssertPromoted(Tenant tenant, TenantMember before)
    {
        Assert.NotEmpty(before.ResourceGroupRoles);
        var promoted = tenant.Members.Single(item => item.Id == before.Id);
        Assert.Equal((TenantRole.Owner, before.Revision + 1), (promoted.Role, promoted.Revision));
        Assert.Equal(before.ResourceGroupRoles, promoted.ResourceGroupRoles);
    }

    private async Task<TenantMember> AddMemberAsync(
        string email,
        TenantRole role,
        params TenantMemberGroupRole[] groupRoles)
    {
        var member = TenantFactory.CreateMember(
            Data.TenantId,
            "member-" + TestScope.UniqueSuffix,
            email,
            TenantRoleAssignment.Create(role, groupRoles));
        await Fixture.DbContext.Tenants.UpdateOneAsync(
            item => item.Id == Data.TenantId,
            Builders<Tenant>.Update.Push(item => item.Members, member));
        return member;
    }

    private async Task<TenantInvitation> InviteAsOwnerAsync(
        string email,
        TenantRole? role,
        params TenantMemberGroupRoleDto[] groupRoles)
    {
        ActAs(Data.UserId, Data.UserEmail);
        using var created = await Client.PostAsJsonAsync(
            $"/api/v1/tenants/{Data.TenantId}/invitations",
            new CreateTenantInvitationBody(email, role, groupRoles));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return await Invitations.Find(item => item.TenantId == Data.TenantId && item.Email == email).SingleAsync();
    }

    private async Task<HttpResponseMessage> AcceptAsync(
        string userId,
        string email,
        TenantInvitation invitation)
    {
        var token = await DeliveryTokenAsync(invitation);
        ActAs(userId, email);
        Client.DefaultRequestHeaders.Remove("X-Test-Email-Verified");
        Client.DefaultRequestHeaders.Add("X-Test-Email-Verified", "true");
        return await Client.PostAsJsonAsync("/api/v1/tenant-invitations/accept", new InvitationTokenBody(token));
    }

    private async Task<List<TenantAuditRecord>> AcceptanceRecordsAsync(string invitationId) =>
        (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitationId))
        .Where(record => record.ActionId == "pole/tenant-invitation.accepted")
        .ToList();

    private Task<Tenant> LoadTenantAsync() =>
        Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();

    private async Task<List<TenantAuditRecord>> TenantRecordsAsync(string subjectId) =>
        (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, subjectId))
        .Where(record => record.ActionId == OwnerRecovered)
        .ToList();

    private async Task<string> DeliveryTokenAsync(TenantInvitation invitation)
    {
        var token = await ApiServices.GetRequiredService<IEnvelopeEncryptionService>()
            .DecryptStringAsync(
                invitation.DeliveryToken,
                EnvelopeEncryptionContext.ForTenant(
                    invitation.TenantId,
                    "TenantInvitation",
                    invitation.Id,
                    "delivery-token",
                    invitation.Revision));
        return Assert.IsType<string>(token.Value);
    }
}
