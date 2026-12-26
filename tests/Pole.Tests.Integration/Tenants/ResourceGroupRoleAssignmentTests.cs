// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Encryption;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Features.Tenants.Application.Endpoints.Members;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

/// <summary>Assigning roles in single resource groups to members and invitations.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class ResourceGroupRoleAssignmentTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string InvitedEmail = "invited@example.test";
    private ResourceGroup alpha = null!;
    private ResourceGroup beta = null!;

    private IMongoCollection<TenantInvitation> Invitations =>
        Fixture.Database.GetCollection<TenantInvitation>("TenantInvitations");

    private string MembersPath => $"/api/v1/tenants/{Data.TenantId}/members";
    private string InvitationsPath => $"/api/v1/tenants/{Data.TenantId}/invitations";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        alpha = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("alpha-group"));
        beta = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("beta-group"));
    }

    [Fact]
    public async Task An_update_replaces_every_role_and_takes_a_new_revision()
    {
        var member = await AddMemberAsync(TenantRole.Viewer);

        var granted = await PutAsync(member, null, 1, (beta, TenantRole.Viewer), (alpha, TenantRole.Admin));
        Assert.Equal(2, granted.Revision);
        Assert.Null(granted.Role);
        var changed = await PutAsync(member, TenantRole.Member, 2, (alpha, TenantRole.Member));
        Assert.Equal(3, changed.Revision);
        // The same roles in another order change nothing.
        Assert.Equal(3, (await PutAsync(member, TenantRole.Member, 3, (alpha, TenantRole.Member))).Revision);

        var stored = await StoredAsync(member.Id);
        Assert.Equal(TenantRole.Member, stored.Role);
        Assert.Equal([new TenantMemberGroupRole(alpha.Id, TenantRole.Member)], stored.ResourceGroupRoles);
        Assert.Equal(2, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.tenants/v1/membership-changed"));
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, member.Id);
        Assert.Equal(2, records.Count);
        Assert.Equal(
            [
                Change("role", "Viewer", null),
                Change("resourceGroupRoles", null, InOrder((alpha.Id, "Admin"), (beta.Id, "Viewer"))),
            ],
            records[0].Changes);
        Assert.Equal(
            [
                Change("role", null, "Member"),
                Change("resourceGroupRoles", InOrder((alpha.Id, "Admin"), (beta.Id, "Viewer")), $"{alpha.Id}: Member"),
            ],
            records[1].Changes);
    }

    [Fact]
    public async Task A_group_role_opens_and_closes_the_group_for_the_member()
    {
        var member = await AddMemberAsync(TenantRole.Viewer);
        await PutAsync(member, null, 1, (alpha, TenantRole.Viewer));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NotFound), await GroupsSeenAsync(member.UserId));

        await PutAsync(member, null, 2, (beta, TenantRole.Viewer));

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.OK), await GroupsSeenAsync(member.UserId));
    }

    [Fact]
    public async Task Unknown_foreign_and_deleting_groups_are_refused_with_one_answer()
    {
        var member = await AddMemberAsync(TenantRole.Viewer);
        var foreign = await Fixture.DbContext.InsertResourceGroupAsync(
            TestData.SeedResourceGroup(ObjectId.GenerateNewId().ToString(), "foreign"));
        await MarkDeletingAsync(beta);
        var answers = new List<string>();

        foreach (var id in new[] { ObjectId.GenerateNewId().ToString(), foreign.Id, beta.Id })
        {
            TenantMemberGroupRoleDto[] roles = [new(alpha.Id, TenantRole.Member), new(id, TenantRole.Viewer)];
            using var update = await Client.PutAsJsonAsync(
                $"{MembersPath}/{member.Id}",
                new UpdateTenantMemberRequestBody(null, roles, 1));
            using var invite = await Client.PostAsJsonAsync(
                InvitationsPath,
                new CreateTenantInvitationBody(InvitedEmail, null, roles));
            foreach (var response in new[] { update, invite })
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(id, problem.RootElement.GetProperty("resourceGroupIds")[0].GetString());
                Assert.Equal(1, problem.RootElement.GetProperty("resourceGroupIds").GetArrayLength());
                answers.Add($"{problem.RootElement.GetProperty("code")} {problem.RootElement.GetProperty("detail")}");
            }
        }

        Assert.StartsWith("tenants.resource-groups.unavailable", Assert.Single(answers.Distinct()));
        Assert.Equal(member.ToJson(), (await StoredAsync(member.Id)).ToJson());
        Assert.Empty(await Invitations.Find(_ => true).ToListAsync());
        Assert.Equal(
            alpha.RegistrationFence,
            (await Fixture.DbContext.ResourceGroups.Find(group => group.Id == alpha.Id).SingleAsync())
            .RegistrationFence);
    }

    /// <summary>An omitted role would be read as Viewer, the enum's default, and an omitted list as no roles.</summary>
    [Theory]
    [InlineData("""{ "role": null, "resourceGroupRoles": [{ "resourceGroupId": "GROUP" }] }""")]
    [InlineData("""{ "role": null, "resourceGroupRoles": [{ "resourceGroupId": "GROUP", "roles": "Admin" }] }""")]
    [InlineData("""{ "role": "Member", "resourceGroupRoles": [{ "role": "Admin" }] }""")]
    [InlineData("""{ "resourceGroupRoles": [{ "resourceGroupId": "GROUP", "role": "Admin" }] }""")]
    [InlineData("""{ "role": "Member" }""")]
    public async Task A_request_that_leaves_out_a_role_field_changes_nothing(string roles)
    {
        var member = await AddMemberAsync(null, (alpha, TenantRole.Admin));
        var invitation = await InviteAsync(null, (alpha, TenantRole.Admin));
        var storedInvitation = await Invitations.Find(item => item.Id == invitation.Id).SingleAsync();

        using var update = await Client.PutAsync($"{MembersPath}/{member.Id}", Json("expectedRevision", 1));
        using var change = await Client.PutAsync($"{InvitationsPath}/{invitation.Id}", Json("expectedRevision", 1));
        using var invite = await Client.PostAsync(InvitationsPath, Json("email", "other@example.test"));

        Assert.All([update, change, invite], answer => Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode));
        Assert.Equal(member.ToJson(), (await StoredAsync(member.Id)).ToJson());
        Assert.Equal(storedInvitation.ToJson(), (await Invitations.Find(_ => true).SingleAsync()).ToJson());

        StringContent Json(string field, JsonNode value)
        {
            var body = JsonNode.Parse(roles.Replace("GROUP", alpha.Id))!;
            body[field] = value;
            return new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
    }

    [Fact]
    public async Task A_role_kept_in_a_deleting_group_does_not_block_another_change()
    {
        var member = await AddMemberAsync(null, (alpha, TenantRole.Viewer), (beta, TenantRole.Viewer));
        await MarkDeletingAsync(beta);

        await PutAsync(member, null, 1, (alpha, TenantRole.Admin), (beta, TenantRole.Viewer));

        using var raised = await Client.PutAsJsonAsync(
            $"{MembersPath}/{member.Id}",
            Body(null, 2, (alpha, TenantRole.Admin), (beta, TenantRole.Admin)));
        Assert.Equal(HttpStatusCode.BadRequest, raised.StatusCode);
    }

    [Fact]
    public async Task Of_two_editors_only_the_first_change_is_saved()
    {
        var member = await AddMemberAsync(TenantRole.Viewer);
        var path = $"{MembersPath}/{member.Id}";

        var responses = await Task.WhenAll(
            Client.PutAsJsonAsync(path, Body(TenantRole.Viewer, 1, (alpha, TenantRole.Member))),
            Client.PutAsJsonAsync(path, Body(TenantRole.Viewer, 1, (beta, TenantRole.Member))));

        var saved = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        var stale = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains("tenants.member.revision-conflict", await stale.Content.ReadAsStringAsync());
        var expected = (await saved.Content.ReadFromJsonAsync<TenantMemberDto>())!.ResourceGroupRoles.Single();
        Assert.Equal(
            expected.ResourceGroupId,
            Assert.Single((await StoredAsync(member.Id)).ResourceGroupRoles).ResourceGroupId);
        foreach (var response in responses)
            response.Dispose();
    }

    [Fact]
    public async Task A_stale_change_of_the_last_owner_reports_the_owner_rule_only_at_the_current_revision()
    {
        var owner = (await TenantAsync()).Members.Single();
        foreach (var (revision, code) in new[]
                 {
                     (owner.Revision, "tenants.member.last-owner"),
                     (owner.Revision + 1, "tenants.member.revision-conflict"),
                 })
        {
            using var response = await Client.PutAsJsonAsync(
                $"{MembersPath}/{owner.Id}",
                Body(null, revision, (alpha, TenantRole.Admin)));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains(code, await response.Content.ReadAsStringAsync());
        }
    }

    /// <summary>Whatever the order, no member and no pending invitation keeps a role in a deleted group.</summary>
    [Fact]
    public async Task Assignments_racing_a_group_deletion_never_outlive_the_group()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup($"racing-{attempt}"));
            var member = await AddMemberAsync(TenantRole.Viewer, $"racing-{attempt}");
            using var scope = ApiServices.CreateScope();
            var assign = Client.PutAsJsonAsync(
                $"{MembersPath}/{member.Id}",
                Body(TenantRole.Viewer, 1, (group, TenantRole.Member)));
            var invite = Client.PostAsJsonAsync(
                InvitationsPath,
                new CreateTenantInvitationBody(
                    $"racing-{attempt}@invited.test",
                    null,
                    [new TenantMemberGroupRoleDto(group.Id, TenantRole.Member)]));
            var delete = DeleteGroupAsync(scope.ServiceProvider, group);
            await Task.WhenAll(assign, invite, delete);

            Assert.Contains((await assign).StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest });
            Assert.Contains((await invite).StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.BadRequest });
            Assert.Empty((await StoredAsync(member.Id)).ResourceGroupRoles);
            Assert.DoesNotContain(
                await Invitations.Find(item => item.Status == TenantInvitationStatus.Pending).ToListAsync(),
                item => item.ResourceGroupRoles.Any(role => role.ResourceGroupId == group.Id));
        }
    }

    [Fact]
    public async Task Admission_and_deletion_of_a_group_conflict_until_the_first_one_commits()
    {
        using var scope = ApiServices.CreateScope();
        var admit = scope.ServiceProvider.GetRequiredService<AdmitResourceGroups>();
        var request = new AdmitResourceGroupsRequest(Data.TenantId, [alpha.Id]);
        using var assigning = await Fixture.Client.StartSessionAsync();
        using var deleting = await Fixture.Client.StartSessionAsync();

        assigning.StartTransaction();
        Assert.IsType<ResourceGroupsAdmitted>((await admit(request, assigning)).Value);
        deleting.StartTransaction();
        await AssertWriteConflictAsync(() => RequestDeletionAsync(deleting));
        await assigning.AbortTransactionAsync();

        // The snapshot still shows the group as active, but the deletion committed after it was taken.
        assigning.StartTransaction();
        await Fixture.DbContext.Tenants.Find(assigning, item => item.Id == Data.TenantId).SingleAsync();
        await MarkDeletingAsync(alpha);
        await AssertWriteConflictAsync(() => admit(request, assigning));

        Task RequestDeletionAsync(IClientSessionHandle session) => Fixture.DbContext.ResourceGroups.ReplaceOneAsync(
            session,
            item => item.Id == alpha.Id,
            alpha.RequestDeletion(DateTime.UtcNow));

        static async Task AssertWriteConflictAsync(Func<Task> write)
        {
            var failure = await Assert.ThrowsAnyAsync<MongoException>(write);
            Assert.True(failure.HasErrorLabel("TransientTransactionError"), failure.Message);
        }
    }

    [Fact]
    public async Task Ending_a_deleted_groups_role_and_changing_roles_do_not_overwrite_each_other()
    {
        var member = await AddMemberAsync(
            TenantRole.Viewer,
            "target",
            (alpha, TenantRole.Member),
            (beta, TenantRole.Member));
        await MarkDeletingAsync(beta);

        var change = Client.PutAsJsonAsync(
            $"{MembersPath}/{member.Id}",
            Body(TenantRole.Viewer, 1, (alpha, TenantRole.Admin), (beta, TenantRole.Member)));
        await Task.WhenAll(change, EndRolesAsync(beta));

        using var response = await change;
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        var expected = response.StatusCode == HttpStatusCode.OK ? TenantRole.Admin : TenantRole.Member;
        Assert.Equal(
            [new TenantMemberGroupRole(alpha.Id, expected)],
            (await StoredAsync(member.Id)).ResourceGroupRoles);
    }

    [Fact]
    public async Task An_invitation_grants_exactly_its_group_roles()
    {
        var invitation = await InviteAsync(null, (alpha, TenantRole.Member), (beta, TenantRole.Viewer));
        var token = await TokenAsync(invitation.Id);

        using var preview = await Client.PostAsJsonAsync(
            "/api/v1/tenant-invitations/preview",
            new InvitationTokenBody(token));
        var shown = (await preview.Content.ReadFromJsonAsync<InvitationPreviewDto>())!;
        Assert.Null(shown.Role);
        Assert.Equal(
            [new(alpha.Name, TenantRole.Member), new(beta.Name, TenantRole.Viewer)],
            shown.ResourceGroupRoles
                .OrderBy(role => role.ResourceGroupName, StringComparer.Ordinal)
                .ToArray<InvitationPreviewGroupRoleDto>());
        Assert.Equal(HttpStatusCode.OK, await AcceptAsync(token));

        var member = (await TenantAsync()).Members.Single(item => item.UserId == "recipient");
        Assert.Null(member.Role);
        Assert.Equal(
            [.. new[] { (alpha.Id, TenantRole.Member), (beta.Id, TenantRole.Viewer) }.Order()],
            member.ResourceGroupRoles.Select(role => (role.ResourceGroupId, role.Role)).Order());
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitation.Id);
        var change = Change("resourceGroupRoles", null, InOrder((alpha.Id, "Member"), (beta.Id, "Viewer")));
        Assert.Equal(
            ["pole/tenant-invitation.created", "pole/tenant-invitation.accepted"],
            records.Select(record => record.ActionId));
        Assert.All(records, record => Assert.Equal([change], record.Changes));
    }

    [Fact]
    public async Task An_invitation_is_unavailable_while_one_of_its_groups_is_being_deleted()
    {
        var invitation = await InviteAsync(TenantRole.Viewer, (alpha, TenantRole.Member), (beta, TenantRole.Viewer));
        var token = await TokenAsync(invitation.Id);
        await MarkDeletingAsync(beta);

        using (var resend = await Client.PostAsJsonAsync(
                   $"{InvitationsPath}/{invitation.Id}/resend",
                   new InvitationRevisionBody(invitation.Revision)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, resend.StatusCode);
            Assert.Contains("tenants.resource-groups.unavailable", await resend.Content.ReadAsStringAsync());
        }

        foreach (var action in new[] { "preview", "onboarding" })
        {
            using var response = await Client.PostAsJsonAsync(
                $"/api/v1/tenant-invitations/{action}",
                new InvitationTokenBody(token));
            Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Gone, await AcceptAsync(token));
        Assert.Single((await TenantAsync()).Members);

        // The deletion then ends that role only: the same link grants what is left.
        await EndRolesAsync(beta);
        Assert.Equal(HttpStatusCode.OK, await AcceptAsync(token));
        var member = (await TenantAsync()).Members.Single(item => item.UserId == "recipient");
        Assert.Equal(TenantRole.Viewer, member.Role);
        Assert.Equal([new TenantMemberGroupRole(alpha.Id, TenantRole.Member)], member.ResourceGroupRoles);
    }

    [Fact]
    public async Task A_deleted_group_ends_its_pending_invitations_once()
    {
        var mixed = await InviteAsync(TenantRole.Viewer, (beta, TenantRole.Member));
        var groupOnly = await InviteAsync("group-only@example.test", null, (beta, TenantRole.Member));
        var unrelated = await InviteAsync("unrelated@example.test", null, (alpha, TenantRole.Member));
        var token = await TokenAsync(groupOnly.Id);

        await EndRolesAsync(beta);
        await EndRolesAsync(beta);

        var stored = (await Invitations.Find(_ => true).ToListAsync()).ToDictionary(item => item.Id);
        Assert.Equal(TenantInvitationStatus.Pending, stored[mixed.Id].Status);
        Assert.Empty(stored[mixed.Id].ResourceGroupRoles);
        Assert.Equal(TenantInvitationStatus.Revoked, stored[groupOnly.Id].Status);
        Assert.Equal(TenantInvitationStatus.Pending, stored[unrelated.Id].Status);
        Assert.Single(stored[unrelated.Id].ResourceGroupRoles);
        Assert.Equal(HttpStatusCode.Gone, await AcceptAsync(token));
        foreach (var (invitation, action, changes) in new[]
                 {
                     (mixed, "updated", new[] { Change("resourceGroupRoles", $"{beta.Id}: Member", null) }),
                     (groupOnly, "revoked", []),
                 })
        {
            var record = Assert.Single(
                await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitation.Id),
                item => item.ActionId == $"pole/tenant-invitation.{action}");
            Assert.Equal(new SystemAuditActorRecord("pole/resource-group-deletion"), record.Actor);
            Assert.Equal(beta.Id, record.Subjects[1].Id);
            Assert.Equal(changes, record.Changes);
        }
    }

    [Fact]
    public async Task An_invitation_update_replaces_its_roles_and_repeating_them_only_resends()
    {
        var invitation = await InviteAsync(TenantRole.Viewer);
        var path = $"{InvitationsPath}/{invitation.Id}";

        for (var revision = 1; revision <= 2; revision++)
        {
            using var response = await Client.PutAsJsonAsync(
                path,
                new UpdateTenantInvitationBody(
                    null,
                    [new TenantMemberGroupRoleDto(alpha.Id, TenantRole.Admin)],
                    revision));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var updated = (await response.Content.ReadFromJsonAsync<InvitationDto>())!;
            Assert.Null(updated.Role);
            Assert.Equal([new TenantMemberGroupRoleDto(alpha.Id, TenantRole.Admin)], updated.ResourceGroupRoles);
        }

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitation.Id);
        Assert.Equal(
            ["pole/tenant-invitation.created", "pole/tenant-invitation.updated", "pole/tenant-invitation.resent"],
            records.Select(record => record.ActionId));
        Assert.Equal(
            [Change("role", "Viewer", null), Change("resourceGroupRoles", null, $"{alpha.Id}: Admin")],
            records[1].Changes);
    }

    [Fact]
    public async Task A_group_invitation_ends_with_its_issuers_authority()
    {
        var administrator = await AddMemberAsync(TenantRole.Admin, "administrator");
        ActAs(administrator.UserId, administrator.Email);
        var invitation = await InviteAsync(null, (alpha, TenantRole.Admin));
        var token = await TokenAsync(invitation.Id);
        ActAs(Data.UserId, Data.UserEmail);
        // An administrator of the group alone does not manage the tenant's members.
        await PutAsync(administrator, null, 1, (alpha, TenantRole.Admin));

        Assert.Equal(HttpStatusCode.Gone, await AcceptAsync(token));
    }

    [Fact]
    public async Task Accepting_changes_no_role_of_an_existing_member()
    {
        var invitation = await InviteAsync(TenantRole.Admin, (beta, TenantRole.Admin));
        var token = await TokenAsync(invitation.Id);
        var member = await AddMemberAsync(null, "recipient", (alpha, TenantRole.Viewer));

        Assert.Equal(HttpStatusCode.OK, await AcceptAsync(token));

        Assert.Equal(member.ToJson(), (await StoredAsync(member.Id)).ToJson());
        var accepted = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, invitation.Id))[^1];
        Assert.Equal("pole/tenant-invitation.accepted", accepted.ActionId);
        Assert.Empty(accepted.Changes);
    }

    [Fact]
    public async Task A_long_list_of_changed_groups_stays_readable_in_the_audit_log()
    {
        var member = await AddMemberAsync(TenantRole.Viewer);
        var groups = new List<(ResourceGroup, TenantRole)>();
        for (var index = 0; index < 20; index++)
            groups.Add(
                (await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup($"many-{index}")),
                    TenantRole.Member));

        await PutAsync(member, TenantRole.Viewer, 1, [.. groups]);

        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, member.Id));
        Assert.EndsWith(" and 6 more", Assert.Single(record.Changes).Values!.After);
    }

    private static AuditChangeRecord Change(
        string field,
        string? before,
        string? after) => new(field, new AuditChangeValuesRecord(before, after));

    private static string InOrder(params (string Id, string Role)[] roles) => string.Join(
        ", ",
        roles.OrderBy(role => role.Id, StringComparer.Ordinal).Select(role => $"{role.Id}: {role.Role}"));

    private static UpdateTenantMemberRequestBody Body(
        TenantRole? role,
        long revision,
        params (ResourceGroup Group, TenantRole Role)[] groups) => new(role, Dtos(groups), revision);

    private static TenantMemberGroupRoleDto[] Dtos((ResourceGroup Group, TenantRole Role)[] groups) =>
        groups.Select(item => new TenantMemberGroupRoleDto(item.Group.Id, item.Role)).ToArray();

    private async Task<TenantMemberDto> PutAsync(
        TenantMember member,
        TenantRole? role,
        long revision,
        params (ResourceGroup, TenantRole)[] groups)
    {
        using var response = await Client.PutAsJsonAsync($"{MembersPath}/{member.Id}", Body(role, revision, groups));
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<TenantMemberDto>())!;
    }

    private Task<TenantMember> AddMemberAsync(TenantRole? role, params (ResourceGroup, TenantRole)[] groups) =>
        AddMemberAsync(role, "target", groups);

    private async Task<TenantMember> AddMemberAsync(
        TenantRole? role,
        string userId,
        params (ResourceGroup Group, TenantRole Role)[] groups)
    {
        var member = TenantFactory.CreateMember(
            Data.TenantId,
            userId,
            $"{userId}@example.test",
            TenantRoleAssignment.Create(
                role,
                groups.Select(item => new TenantMemberGroupRole(item.Group.Id, item.Role))));
        await Fixture.DbContext.Tenants.UpdateOneAsync(
            item => item.Id == Data.TenantId,
            Builders<Tenant>.Update.Push(item => item.Members, member));
        return await StoredAsync(member.Id);
    }

    private Task<InvitationDto> InviteAsync(TenantRole? role, params (ResourceGroup, TenantRole)[] groups) =>
        InviteAsync(InvitedEmail, role, groups);

    private async Task<InvitationDto> InviteAsync(
        string email,
        TenantRole? role,
        params (ResourceGroup, TenantRole)[] groups)
    {
        using var response = await Client.PostAsJsonAsync(
            InvitationsPath,
            new CreateTenantInvitationBody(email, role, Dtos(groups)));
        Assert.True(
            response.StatusCode == HttpStatusCode.Created,
            $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<InvitationDto>())!;
    }

    private Task<Tenant> TenantAsync() =>
        Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();

    private async Task<TenantMember> StoredAsync(string memberId) =>
        (await TenantAsync()).Members.Single(member => member.Id == memberId);

    private Task MarkDeletingAsync(ResourceGroup group) => Fixture.DbContext.ResourceGroups.ReplaceOneAsync(
        item => item.Id == group.Id,
        group.RequestDeletion(DateTime.UtcNow));

    private async Task DeleteGroupAsync(IServiceProvider services, ResourceGroup group)
    {
        var outcome = await services.GetRequiredService<BeginResourceGroupDeletion>()(
            Data.TenantId,
            group.Id,
            TestAuditActors.User);
        Assert.IsType<ResourceGroupDeletionCompleted>(outcome.Value);
        // The event of a committed deletion may be handled while an assignment is still in flight.
        await EndRolesAsync(group);
    }

    private async Task EndRolesAsync(ResourceGroup group)
    {
        using var scope = ApiServices.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RemoveResourceGroupRoles>()(
            new RemoveResourceGroupRolesRequest(Data.TenantId, group.Id, group.Name));
    }

    private async Task<(HttpStatusCode Alpha, HttpStatusCode Beta)> GroupsSeenAsync(string userId)
    {
        ActAs(userId, $"{userId}@example.test");
        using var first = await Client.GetAsync($"/api/v1/resource-groups/{alpha.Id}");
        using var second = await Client.GetAsync($"/api/v1/resource-groups/{beta.Id}");
        ActAs(Data.UserId, Data.UserEmail);
        return (first.StatusCode, second.StatusCode);
    }

    private async Task<HttpStatusCode> AcceptAsync(string token)
    {
        ActAs("recipient", InvitedEmail);
        Client.DefaultRequestHeaders.Remove("X-Test-Email-Verified");
        Client.DefaultRequestHeaders.Add("X-Test-Email-Verified", "true");
        using var response = await Client.PostAsJsonAsync(
            "/api/v1/tenant-invitations/accept",
            new InvitationTokenBody(token));
        ActAs(Data.UserId, Data.UserEmail);
        return response.StatusCode;
    }

    private void ActAs(string userId, string email)
    {
        Client.DefaultRequestHeaders.Remove(TestAuthenticationHandler.UserHeader);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.UserHeader, userId);
        Client.DefaultRequestHeaders.Remove(TestAuthenticationHandler.EmailHeader);
        Client.DefaultRequestHeaders.Add(TestAuthenticationHandler.EmailHeader, email);
    }

    private async Task<string> TokenAsync(string invitationId)
    {
        var invitation = await Invitations.Find(item => item.Id == invitationId).SingleAsync();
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
