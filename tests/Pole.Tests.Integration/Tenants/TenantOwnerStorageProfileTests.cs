using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Domain;
using Pole.Features.Tenants.Events;
using Pole.Features.Events.Abstractions;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

[Collection(IntegrationTestCollection.Global2)]
public sealed class TenantOwnerStorageProfileTests(
    MongoReplicaSetFixture fixture
)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Concurrent_demotion_and_removal_preserve_one_owner_and_emit_only_committed_changes(bool embedded) =>
        StorageProfileTestStore.RunAsync(
            fixture,
            embedded,
            async (database, services) =>
            {
                var tenant = TenantFactory.Create("Owners");
                var first = TenantFactory.CreateMember(tenant.Id, "first", "first@example.test", TenantRole.Owner);
                var second = TenantFactory.CreateMember(tenant.Id, "second", "second@example.test", TenantRole.Owner);
                var third = TenantFactory.CreateMember(tenant.Id, "third", "third@example.test", TenantRole.Owner);
                var fourth = TenantFactory.CreateMember(tenant.Id, "fourth", "fourth@example.test", TenantRole.Owner);
                var viewer = TenantFactory.CreateMember(tenant.Id, "viewer", "viewer@example.test", TenantRole.Viewer);
                var other = TenantFactory.Create("Other owners");
                var otherOwner = TenantFactory.CreateMember(other.Id, "other", "other@example.test", TenantRole.Owner);
                var tenants = database.DbContext.Tenants;
                await tenants.InsertManyAsync(
                [
                    tenant with { Members = [viewer, first, second, third, fourth] },
                    other with { Members = [otherOwner] },
                ]);
                var remove = services.GetRequiredService<PersistRemovedTenantMember>();
                var demote = services.GetRequiredService<PersistUpdatedTenantMemberRole>();

                Assert.IsType<TenantMemberNotFound>((await remove(new(tenant.Id, otherOwner.Id))).Value);
                var changed = Assert.IsType<TenantMember>(
                    (await demote(new(tenant.Id, third.Id, TenantRole.Member))).Value);
                Assert.Equal((third.Id, TenantRole.Member), (changed.Id, changed.Role));
                Assert.Equal(
                    fourth.Id,
                    Assert.IsType<TenantMemberRemoved>((await remove(new(tenant.Id, fourth.Id))).Value).MemberId);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                async Task<PersistUpdatedTenantMemberRoleOutcome> DemoteOwner()
                {
                    await start.Task;
                    return await demote(new(tenant.Id, second.Id, TenantRole.Viewer));
                }

                async Task<PersistRemovedTenantMemberOutcome> RemoveOwner()
                {
                    await start.Task;
                    return await remove(new(tenant.Id, first.Id));
                }

                var demotion = DemoteOwner();
                var removal = RemoveOwner();
                start.SetResult();
                await Task.WhenAll(demotion, removal);

                var stored = await tenants.Find(item => item.Id == tenant.Id).SingleAsync();
                var last = Assert.Single(stored.Members, member => member.Role == TenantRole.Owner);
                if (last.Id == first.Id)
                {
                    Assert.Equal(second.Id, Assert.IsType<TenantMember>((await demotion).Value).Id);
                    Assert.Equal(TenantRole.Viewer, stored.Members.Single(member => member.Id == second.Id).Role);
                    Assert.IsType<TenantLastOwner>((await removal).Value);
                }
                else
                {
                    Assert.Equal(second.Id, last.Id);
                    Assert.Equal(first.Id, Assert.IsType<TenantMemberRemoved>((await removal).Value).MemberId);
                    Assert.DoesNotContain(stored.Members, member => member.Id == first.Id);
                    Assert.IsType<TenantLastOwner>((await demotion).Value);
                }

                Assert.IsType<TenantLastOwner>((await demote(new(tenant.Id, last.Id, TenantRole.Member))).Value);
                Assert.IsType<TenantLastOwner>((await remove(new(tenant.Id, last.Id))).Value);
                Assert.IsType<TenantMemberRemoved>((await remove(new(tenant.Id, viewer.Id))).Value);
                var remaining = await tenants.Find(item => item.Id == tenant.Id).SingleAsync();
                Assert.DoesNotContain(remaining.Members, member => member.Id == viewer.Id);
                Assert.Equal(last, Assert.Single(remaining.Members, member => member.Role == TenantRole.Owner));
                Assert.Equal(
                    otherOwner.Id,
                    Assert.Single((await tenants.Find(item => item.Id == other.Id).SingleAsync()).Members).Id);
                var events = await database.DbContext
                    .OutboxMessages
                    .Find(message => message.EventType == "pole.tenants/v1/membership-changed")
                    .ToListAsync();
                var changedSubjects = events
                    .Select(message => JsonSerializer.Deserialize<TenantMembershipChangedEvent>(
                        message.PayloadJson,
                        EventExtensions.SerializerOptions)!.UserId)
                    .Order(StringComparer.Ordinal);
                string[] expectedSubjects = ["fourth", "third", "viewer", last.Id == first.Id ? "second" : "first"];
                Assert.Equal(expectedSubjects.Order(StringComparer.Ordinal), changedSubjects);
                Assert.All(events, message => Assert.Equal(tenant.Id, message.TenantId));
            });
}
