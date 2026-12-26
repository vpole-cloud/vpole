// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Encryption;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Features.Tenants.Application.Endpoints.Members;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Domain;
using Pole.Features.Users.Contracts;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

[Collection(IntegrationTestCollection.Global3)]
public sealed class TenantAccessAuditTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string InvitedEmail = "invited@example.test";

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.AddSingleton<IOptions<InvitationOptions>>(
            Options.Create(
                new InvitationOptions
                {
                    FrontendUrl = "https://console.example.test",
                }));
        services.AddSingleton<StartInvitedIdentity>((_, _) =>
            Task.FromResult<StartInvitedIdentityOutcome>(new InvitedIdentityStarted("recipient", true)));
    }

    [Fact]
    public async Task Invitation_changes_are_recorded_for_administrators_without_tokens()
    {
        var path = $"/api/v1/tenants/{Data.TenantId}/invitations";
        using var created = await Client.PostAsJsonAsync(
            path,
            new CreateTenantInvitationBody(InvitedEmail, TenantRole.Member, []));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var invitation = (await created.Content.ReadFromJsonAsync<InvitationDto>())!;
        var tokens = new List<string> { await TokenAsync(invitation.Id) };

        var revision = await ChangeAsync(
            Client.PutAsJsonAsync(
                $"{path}/{invitation.Id}",
                new UpdateTenantInvitationBody(TenantRole.Member, [], invitation.Revision)));
        tokens.Add(await TokenAsync(invitation.Id));
        revision = await ChangeAsync(
            Client.PutAsJsonAsync(
                $"{path}/{invitation.Id}",
                new UpdateTenantInvitationBody(TenantRole.Admin, [], revision)));
        tokens.Add(await TokenAsync(invitation.Id));
        using var stale = await Client.PostAsJsonAsync(
            $"{path}/{invitation.Id}/resend",
            new InvitationRevisionBody(invitation.Revision));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        revision = await ChangeAsync(
            Client.PostAsJsonAsync($"{path}/{invitation.Id}/resend", new InvitationRevisionBody(revision)));
        tokens.Add(await TokenAsync(invitation.Id));
        await ChangeAsync(
            Client.PostAsJsonAsync($"{path}/{invitation.Id}/revoke", new InvitationRevisionBody(revision)));
        using var repeated = await Client.PostAsJsonAsync(
            $"{path}/{invitation.Id}/revoke",
            new InvitationRevisionBody(revision + 1));
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitation.Id);
        Assert.Equal(
            [
                "pole/tenant-invitation.created",
                "pole/tenant-invitation.resent",
                "pole/tenant-invitation.updated",
                "pole/tenant-invitation.resent",
                "pole/tenant-invitation.revoked",
            ],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
                Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
                Assert.Equal(
                    [new AuditSubjectRecord("pole/tenant-invitation", invitation.Id, InvitedEmail, null, null)],
                    record.Subjects);
            });
        Assert.Equal([new AuditChangeRecord("role", new AuditChangeValuesRecord(null, "Member"))], records[0].Changes);
        Assert.Empty(records[1].Changes);
        Assert.Equal(
            [new AuditChangeRecord("role", new AuditChangeValuesRecord("Member", "Admin"))],
            records[2].Changes);

        var stored = (await Fixture.Database
                .GetCollection<BsonDocument>("TenantAuditRecords")
                .Find(Builders<BsonDocument>.Filter.Eq("TenantId", Data.TenantId))
                .ToListAsync()).Select(document => document.ToJson())
            .ToList();
        Assert.All(tokens, token => Assert.All(stored, document => Assert.DoesNotContain(token, document)));
        Assert.All(stored, document => Assert.DoesNotContain("TokenHash", document));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_invitation_is_recorded_once_with_the_accepting_user_as_actor(bool alreadyMember)
    {
        using var created = await Client.PostAsJsonAsync(
            $"/api/v1/tenants/{Data.TenantId}/invitations",
            new CreateTenantInvitationBody(InvitedEmail, TenantRole.Viewer, []));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var invitation = (await created.Content.ReadFromJsonAsync<InvitationDto>())!;
        var token = await TokenAsync(invitation.Id);
        if (alreadyMember)
            await Fixture.DbContext.Tenants.UpdateOneAsync(
                item => item.Id == Data.TenantId,
                Builders<Tenant>.Update.Push(
                    item => item.Members,
                    TenantFactory.CreateMember(Data.TenantId, "recipient", InvitedEmail, TenantRole.Admin)));
        Client.DefaultRequestHeaders.Remove(TestAuthenticationHandler.UserHeader);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, "recipient");
        Client.DefaultRequestHeaders.Remove(TestAuthenticationHandler.EmailHeader);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.EmailHeader, InvitedEmail);
        Client.DefaultRequestHeaders.Add("X-Test-Email-Verified", "true");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var accepted = await Client.PostAsJsonAsync(
                "/api/v1/tenant-invitations/accept",
                new InvitationTokenBody(token));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }

        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        var member = tenant.Members.Single(item => item.UserId == "recipient");
        var record = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitation.Id),
            item => item.ActionId == "pole/tenant-invitation.accepted");
        Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
        Assert.Equal(new UserAuditActorRecord("recipient", InvitedEmail), record.Actor);
        Assert.Equal(
            [
                new AuditSubjectRecord("pole/tenant-invitation", invitation.Id, InvitedEmail, null, null),
                new AuditSubjectRecord("pole/tenant-member", member.Id, InvitedEmail, null, null),
            ],
            record.Subjects);
        // An existing member keeps their role, so the acceptance grants none.
        Assert.Equal(alreadyMember ? TenantRole.Admin : TenantRole.Viewer, member.Role);
        Assert.Equal(
            alreadyMember ? [] : [new AuditChangeRecord("role", new AuditChangeValuesRecord(null, "Viewer"))],
            record.Changes);
    }

    [Fact]
    public async Task Member_role_changes_and_removal_are_recorded_and_rejections_are_not()
    {
        var member = TenantFactory.CreateMember(Data.TenantId, "target", "target@example.test", TenantRole.Member);
        await Fixture.DbContext.Tenants.UpdateOneAsync(
            item => item.Id == Data.TenantId,
            Builders<Tenant>.Update.Push(item => item.Members, member));
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        var owner = tenant.Members.Single(item => item.UserId == Data.UserId);
        var path = $"/api/v1/tenants/{Data.TenantId}/members";

        using var unchanged = await Client.PutAsJsonAsync(
            $"{path}/{member.Id}",
            new UpdateTenantMemberRequestBody(TenantRole.Member, [], 1));
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        using var changed = await Client.PutAsJsonAsync(
            $"{path}/{member.Id}",
            new UpdateTenantMemberRequestBody(TenantRole.Admin, [], 1));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using var lastOwner = await Client.PutAsJsonAsync(
            $"{path}/{owner.Id}",
            new UpdateTenantMemberRequestBody(TenantRole.Viewer, [], 1));
        Assert.Equal(HttpStatusCode.Conflict, lastOwner.StatusCode);
        using var removed = await Client.DeleteAsync($"{path}/{member.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, member.Id);
        Assert.Equal(
            ["pole/tenant-member.role-changed", "pole/tenant-member.removed"],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
                Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
                Assert.Equal(
                    [new AuditSubjectRecord("pole/tenant-member", member.Id, "target@example.test", null, null)],
                    record.Subjects);
            });
        Assert.Equal(
            [new AuditChangeRecord("role", new AuditChangeValuesRecord("Member", "Admin"))],
            records[0].Changes);
        Assert.Equal([new AuditChangeRecord("role", new AuditChangeValuesRecord("Admin", null))], records[1].Changes);
        Assert.Empty(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, owner.Id));
    }

    private static async Task<long> ChangeAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<InvitationDto>())!.Revision;
    }

    private async Task<string> TokenAsync(string invitationId)
    {
        var invitation = await Fixture.Database
            .GetCollection<TenantInvitation>("TenantInvitations")
            .Find(item => item.Id == invitationId)
            .SingleAsync();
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
