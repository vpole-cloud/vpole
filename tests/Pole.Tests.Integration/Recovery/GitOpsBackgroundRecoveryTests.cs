using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Events;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Recovery;

[Collection(IntegrationTestCollection.Global2)]
public sealed class GitOpsBackgroundRecoveryTests(
    MongoReplicaSetFixture fixture
) : BackgroundRecoveryTests(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Git_recovery_dispatches_due_sources_and_rejects_cross_tenant_joins(bool embedded) => RunAsync(
        embedded,
        async (database, services) =>
        {
            var now = DateTime.UtcNow;
            var pending = new GitSourceIdentity(TenantA, Id(10));
            var poll = new GitSourceIdentity(TenantB, Id(11));
            var due = new GitSourceIdentity(TenantA, Id(12));
            var future = new GitSourceIdentity(TenantB, Id(13));
            var foreign = new GitSourceIdentity(TenantB, pending.SourceId);
            var sources = services.GetRequiredService<IMongoCollection<RepositorySource>>();
            var states = services.GetRequiredService<IMongoCollection<GitSynchronizationState>>();
            var runs = services.GetRequiredService<IMongoCollection<GitReconciliationRun>>();
            var repository = new GitRepositoryLocation("github", Id(80), "test", "main", "manifests");
            foreach (var source in new[] { pending, poll, due, future })
                await sources.InsertOneAsync(
                    RepositorySourceFactory.Create(
                        source,
                        repository,
                        new GitSyncPolicy(TimeSpan.FromHours(1)),
                        new GitSourceAudit("fixture-user", now),
                        source.SourceId,
                        "fixture",
                        "https://example.test/repository"));
            var pendingState = GitSynchronizationStateFactory.Create(pending, now.AddDays(1));
            var foreignState = GitSynchronizationStateFactory.Create(foreign, now.AddDays(-1));
            await states.InsertManyAsync(
            [
                pendingState.RequestSync(pendingState.Pending),
                GitSynchronizationStateFactory.Create(poll, now.AddDays(-1)),
                foreignState.RequestSync(foreignState.Pending),
            ]);

            GitReconciliationRun Delayed(
                GitSourceIdentity identity,
                int number,
                DateTime deadline) => GitReconciliationRunFactory.Create(
                    new GitRunStamp(identity, Id(number), 1, 1, 1),
                    repository,
                    new GitRunInitiator(GitRunTrigger.Poll, null),
                    now,
                    new GitInputUnresolved(),
                    null) with
                {
                    State = new GitRunDelayed(1, deadline)
                };

            await runs.InsertManyAsync(
            [
                Delayed(due, 20, now.AddDays(-1)), Delayed(future, 21, now.AddDays(1)),
                Delayed(foreign, 22, now.AddDays(-1))
            ]);

            await services.GetRequiredService<GitSourceRecoveryScanner>().ScanAsync(default);

            var dispatched = Enqueued(services)
                .Select(job =>
                {
                    Assert.Equal(typeof(RepositorySourceJob), job.Type);
                    return (Assert.IsType<string>(job.Args[0]), Assert.IsType<string>(job.Args[1]));
                });
            Assert.Equal(
                new[] { pending, poll, due }.Select(x => (x.TenantId, x.SourceId)).Order(),
                dispatched.Order());
            var receipts = services.GetRequiredService<IMongoCollection<GitSourceRequestReceipt>>();
            var receipt = Assert.Single(
                await receipts.Find(FilterDefinition<GitSourceRequestReceipt>.Empty).ToListAsync());
            Assert.Equal((poll.TenantId, poll.SourceId, 1L), (receipt.TenantId, receipt.SourceId, receipt.Generation));
            var storedPoll = await states.Find(x => x.Source == poll).SingleAsync();
            Assert.Equal(1L, storedPoll.RequestedGeneration);
            var unchanged = await states.Find(x => x.Source == foreign).SingleAsync();
            Assert.Equal((1L, 0L), (unchanged.RequestedGeneration, unchanged.MutationVersion));
            var message = Assert.Single(
                await database.DbContext.OutboxMessages.Find(FilterDefinition<OutboxMessage>.Empty).ToListAsync());
            Assert.Equal("pole.gitops/v1/source-work-requested", message.EventType);
            var payload = JsonSerializer.Deserialize<GitSourceWorkRequested>(
                message.PayloadJson,
                JsonSerializerOptions.Web)!;
            Assert.Equal(
                (poll.TenantId, poll.TenantId, poll.SourceId),
                (message.TenantId, payload.EventCore.TenantId, payload.SourceId));
        });
}
