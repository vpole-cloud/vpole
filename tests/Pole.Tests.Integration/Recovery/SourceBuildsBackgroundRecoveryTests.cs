using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.SourceBuilds.Application.Execution.Queueing;
using Pole.Features.SourceBuilds.Application.Jobs;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.SourceBuilds.Events;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Recovery;

[Collection(IntegrationTestCollection.Global2)]
public sealed class SourceBuildsBackgroundRecoveryTests(
    MongoReplicaSetFixture fixture
) : BackgroundRecoveryTests(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Source_build_recovery_dispatches_only_eligible_jobs_for_each_owner(bool embedded) => RunAsync(
        embedded,
        async (database, services) =>
        {
            var now = DateTime.UtcNow;
            var stale = now.AddHours(-2);
            var expired = new ClaimedSourceBuildExecution("worker", 1, stale);
            var queued = Build(TenantA, 11, stale, webService: 61);
            var abandoned = Build(TenantB, 12, stale, webService: 61).StartCloning(stale) with { Execution = expired };
            var terminal = Build(TenantA, 13, stale).Fail(SourceBuildPhase.Queued, "test", "finished", stale) with
            {
                Execution = expired
            };
            var live = Build(TenantA, 14, stale).StartCloning(stale) with
            {
                Execution = expired with { ExpiresAtUtc = now.AddHours(1) }
            };
            var recent = Build(TenantB, 15, now);
            await database.DbContext.SourceBuildJobs.InsertManyAsync([live, terminal, recent, queued, abandoned]);
            await services.GetRequiredService<SourceBuildQueueRecoveryJob>().RecoverAsync();

            var byId = (await database.DbContext
                .SourceBuildJobs
                .Find(FilterDefinition<SourceBuildJob>.Empty)
                .ToListAsync()).ToDictionary(job => job.Id);
            var owners = Enqueued(services)
                .Select(job =>
                {
                    Assert.Equal(typeof(SourceBuildJobExecutor), job.Type);
                    var id = Assert.IsType<string>(Assert.Single(job.Args));
                    return (TenantId: byId[id].TenantId, Id: id);
                })
                .Order()
                .ToArray();
            Assert.Equal([(TenantA, queued.Id), (TenantB, abandoned.Id)], owners);

            // Dispatch carries a globally unique build ID. The executor takes its tenant from the claimed document.
            var claim = services.GetRequiredService<ClaimQueuedSourceBuildJob>();
            foreach (var owner in owners)
            {
                var request = new ClaimSourceBuildJobRequest(owner.Id, "recovery-test-worker");
                var claimed = Assert.IsType<SourceBuildJob>(await claim(request));
                Assert.Equal(owner.TenantId, claimed.TenantId);
                Assert.Equal(
                    owner.Id == queued.Id ? 1L : 2L,
                    Assert.IsType<ClaimedSourceBuildExecution>(claimed.Execution).Attempt);
                Assert.Null(await claim(request));
            }

            var messages = await database.DbContext
                .OutboxMessages
                .Find(FilterDefinition<OutboxMessage>.Empty)
                .ToListAsync();
            var changed = messages.Select(message =>
            {
                Assert.Equal("pole.source-builds/v1/source-build-job-state-changed", message.EventType);
                var payload = JsonSerializer.Deserialize<SourceBuildJobStateChangedEvent>(
                    message.PayloadJson,
                    JsonSerializerOptions.Web)!;
                Assert.Equal("Cloning", payload.State);
                Assert.Equal(byId[payload.BuildJobId].TenantId, message.TenantId);
                Assert.Equal(message.TenantId, payload.EventCore.TenantId);
                return (payload.EventCore.TenantId, payload.BuildJobId);
            });
            Assert.Equal(owners, changed.Order());
        });

    private static SourceBuildJob Build(
        string tenant,
        int number,
        DateTime now,
        int? webService = null) => SourceBuildJobFactory.CreateManual(
        tenant,
        Id(30),
        Id(31),
        Id(webService ?? (number + 50)),
        "main",
        "abc123",
        new SourceBuildInputVersion(1, 1, 1),
        new SourceBuildRecipe("FROM scratch"),
        "test-user",
        "user@example.test",
        new SourceBuildJobFactory.CreateOptions(Id(number), now));
}
