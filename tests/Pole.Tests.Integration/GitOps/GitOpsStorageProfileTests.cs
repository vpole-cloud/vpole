using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global2)]
public sealed class GitOpsStorageProfileTests(
    MongoReplicaSetFixture fixture
)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Inventory_counts_pending_removal_per_tenant_and_source(bool embedded) =>
        StorageProfileTestStore.RunAsync(
            fixture,
            embedded,
            async (_, services) =>
            {
                var tenant = ObjectId.GenerateNewId().ToString();
                var other = ObjectId.GenerateNewId().ToString();
                var source = new GitSourceIdentity(tenant, "one");
                var empty = new GitSourceIdentity(tenant, "two");
                var foreign = new GitSourceIdentity(other, "three");
                var now = DateTime.UtcNow;
                var sources = services.GetRequiredService<IMongoCollection<RepositorySource>>();
                var states = services.GetRequiredService<IMongoCollection<GitSynchronizationState>>();
                foreach (var identity in new[] { source, empty, foreign })
                {
                    var location = new GitRepositoryLocation(
                        "github",
                        "connection",
                        identity.SourceId,
                        "main",
                        "manifests");
                    await sources.InsertOneAsync(
                        RepositorySourceFactory.Create(
                            identity,
                            location,
                            new GitSyncPolicy(TimeSpan.FromHours(1)),
                            new GitSourceAudit("actor", now),
                            identity.SourceId,
                            "hash",
                            "https://example.test/repo"));
                    await states.InsertOneAsync(GitSynchronizationStateFactory.Create(identity, now));
                }

                var inventory = services.GetRequiredService<IMongoCollection<ManagedDeclaration>>();
                await inventory.InsertManyAsync(
                [
                    Entry(source, "pending", true), Entry(source, "active", false), Entry(foreign, "pending", true),
                    Entry(new GitSourceIdentity(other, source.SourceId), "foreign-overlap", true),
                ]);
                var queries = services.GetRequiredService<GitRepositoryQueries>();
                var page = await queries.ListAsync(tenant, 1, 10, default);
                Assert.Equal(2, page.Items.Count);
                var populated = Assert.Single(page.Items, item => item.Id == source.SourceId).Inventory;
                Assert.Equal((2L, 1L), (populated.Owned, populated.PendingRemoval));
                var zero = Assert.Single(page.Items, item => item.Id == empty.SourceId).Inventory;
                Assert.Equal((0L, 0L), (zero.Owned, zero.PendingRemoval));
                var foreignView = await queries.SourceAsync(other, foreign.SourceId, default);
                Assert.NotNull(foreignView);
                Assert.Equal((1L, 1L), (foreignView.Inventory.Owned, foreignView.Inventory.PendingRemoval));
                Assert.Null(await queries.SourceAsync(other, source.SourceId, default));
            });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Resource_group_lookup_matches_the_whole_escaped_name_in_its_tenant(bool embedded) =>
        StorageProfileTestStore.RunAsync(
            fixture,
            embedded,
            async (database, services) =>
            {
                var tenant = ObjectId.GenerateNewId().ToString();
                var other = ObjectId.GenerateNewId().ToString();
                var group = ResourceGroupFactory.Create(
                    tenant,
                    "Team.A+B",
                    "",
                    ResourceGroupFactory.DefaultCreateOptions);
                var foreign = ResourceGroupFactory.Create(
                    other,
                    "Team.A+B",
                    "",
                    ResourceGroupFactory.DefaultCreateOptions);
                var sibling = ResourceGroupFactory.Create(
                    tenant,
                    "Team.A+B-extra",
                    "",
                    ResourceGroupFactory.DefaultCreateOptions);
                await database.DbContext.ResourceGroups.InsertManyAsync([sibling, foreign, group]);
                var registry = services.GetRequiredService<DeclarativeProviderRegistry>();
                var provider
                    = Assert.IsAssignableFrom<IDeclarativeResourcePlanningProvider>(registry.Find("ResourceGroup"));
                using var session = await database.Client.StartSessionAsync();
                session.StartTransaction();

                Task<ReadCurrentDeclarationOutcome> Read(string tenantId, string name) => provider.ReadCurrentAsync(
                    new(tenantId, new ResourceAddress("ResourceGroup", name)),
                    session,
                    default);

                Assert.Equal(
                    group.Id,
                    Assert.IsType<CurrentDeclaration>((await Read(tenant, "tEAm.a+b")).Value).ResourceId);
                Assert.Equal(
                    foreign.Id,
                    Assert.IsType<CurrentDeclaration>((await Read(other, "TEAM.A+B")).Value).ResourceId);
                Assert.IsType<CurrentDeclarationMissing>((await Read(tenant, "Team.A")).Value);
                Assert.IsType<CurrentDeclarationMissing>((await Read(tenant, "TeamXAAAB")).Value);
                Assert.IsType<CurrentDeclarationMissing>((await Read(other, sibling.Name)).Value);
                await session.CommitTransactionAsync();
            });

    private static ManagedDeclaration Entry(
        GitSourceIdentity identity,
        string name,
        bool pending) => new(
        ObjectId.GenerateNewId().ToString(),
        identity.TenantId,
        "ResourceGroup",
        name,
        identity.SourceId,
        "https://example.test/repo",
        ObjectId.GenerateNewId().ToString(),
        "hash",
        null,
        null,
        pending,
        "run",
        "Prepare",
        0,
        GitResourceMaterialization.Created,
        GitManagedProjectionsFactory.Empty());
}
