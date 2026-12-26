// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Tenants.Application.Consumers;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

/// <summary>A deleted resource group ends the roles assigned in it, once, and nothing else.</summary>
[Collection(IntegrationTestCollection.Global2)]
public sealed class ResourceGroupRoleRemovalTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture, IntegrationSchemaProfile.Identity)
{
    private const string EventType = "pole.tenants/v1/membership-changed";
    private static readonly string Deleted = ObjectId.GenerateNewId().ToString();
    private static readonly string Kept = ObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task The_deleted_group_ends_its_roles_and_memberships_without_another_role()
    {
        var tenant = TenantFactory.Create("deleted group");
        var owner = Member(tenant.Id, "owner", TenantRole.Owner, Deleted);
        var elsewhere = Member(tenant.Id, "elsewhere", null, Deleted, Kept);
        var groupOnly = Member(tenant.Id, "group-only", null, Deleted) with { IsDefault = true };
        var unrelated = Member(tenant.Id, "unrelated", null, Kept);
        tenant = tenant with { Members = [owner, elsewhere, groupOnly, unrelated] };
        var other = TenantFactory.Create("other tenant");
        other = other with { Members = [Member(other.Id, "group-only", TenantRole.Viewer)] };
        await DbContext.Tenants.InsertManyAsync([tenant, other]);

        // MassTransit may deliver the event again; the second delivery finds nothing to change.
        await HandleAsync(tenant.Id);
        await HandleAsync(tenant.Id);

        var stored = await DbContext.Tenants.Find(item => item.Id == tenant.Id).SingleAsync();
        Assert.Equal(["owner", "elsewhere", "unrelated"], stored.Members.Select(member => member.UserId));
        Assert.Equal(TenantRole.Owner, stored.Members[0].Role);
        Assert.Empty(stored.Members[0].ResourceGroupRoles);
        Assert.Equal([new TenantMemberGroupRole(Kept, TenantRole.Member)], stored.Members[1].ResourceGroupRoles);
        Assert.Equal([new TenantMemberGroupRole(Kept, TenantRole.Member)], stored.Members[2].ResourceGroupRoles);

        // The removed member's default moves to a tenant they still belong to.
        Assert.True(
            Assert.Single((await DbContext.Tenants.Find(item => item.Id == other.Id).SingleAsync()).Members).IsDefault);
        Assert.Equal(3, await DbContext.CountAllOutboxMessagesAsync(EventType));
        Assert.Equal(1, await DbContext.CountAllOutboxMessagesAsync("pole.tenants/v1/membership-ended"));

        var change = new AuditChangeRecord(
            "resourceGroupRoles",
            new AuditChangeValuesRecord($"{Deleted}: Member", null));
        foreach (var (member, action) in new[]
                 {
                     (owner, "pole/tenant-member.role-changed"),
                     (elsewhere, "pole/tenant-member.role-changed"),
                     (groupOnly, "pole/tenant-member.removed"),
                 })
        {
            var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(tenant.Id, member.Id));
            Assert.Equal(action, record.ActionId);
            Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
            Assert.Equal(new SystemAuditActorRecord("pole/resource-group-deletion"), record.Actor);
            Assert.Equal(
                [
                    new AuditSubjectRecord("pole/tenant-member", member.Id, member.Email, null, null),
                    new AuditSubjectRecord("pole/resource-group", Deleted, "deleted", Deleted, null),
                ],
                record.Subjects);
            Assert.Equal([change], record.Changes);
        }

        Assert.Empty(await Fixture.Database.AuditRecordsForAsync(tenant.Id, unrelated.Id));
    }

    [Fact]
    public async Task Another_tenants_members_and_a_missing_tenant_are_untouched()
    {
        var tenant = TenantFactory.Create("untouched");
        tenant = tenant with { Members = [Member(tenant.Id, "member", null, Deleted)] };
        await DbContext.Tenants.InsertOneAsync(tenant);

        await HandleAsync(ObjectId.GenerateNewId().ToString());

        Assert.Equal(
            tenant.ToJson(),
            (await DbContext.Tenants.Find(item => item.Id == tenant.Id).SingleAsync()).ToJson());
        Assert.Equal(0, await DbContext.CountAllOutboxMessagesAsync(EventType));
    }

    private async Task HandleAsync(string tenantId)
    {
        using var scope = Services.CreateScope();
        var consumer = new RemoveRolesOnResourceGroupDeletedConsumer(
            scope.ServiceProvider.GetRequiredService<RemoveResourceGroupRoles>());
        await consumer.Handle(
            new ResourceGroupDeletedEvent(Deleted, "deleted", "", [], 2)
            {
                EventCore = EventCore.Create(tenantId),
            });
    }

    private static TenantMember Member(
        string tenantId,
        string userId,
        TenantRole? role,
        params string[] groups) =>
        TenantFactory.CreateMember(tenantId, userId, $"{userId}@example.test", TenantRole.Viewer) with
        {
            Role = role,
            ResourceGroupRoles = [.. groups.Select(group => new TenantMemberGroupRole(group, TenantRole.Member))],
        };
}
