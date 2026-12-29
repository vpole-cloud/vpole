// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Application;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitProviders.Application;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.SourceBuilds.Application.Configurations;
using Pole.Features.SourceBuilds.Application.Execution;
using Pole.Features.SourceBuilds.Application.Execution.Queueing;
using Pole.Features.SourceBuilds.Application.Realtime;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.SourceBuilds.Events;
using Pole.Observability;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.SourceBuilds;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class SourceBuildRealtimePersistenceTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string EventName = "pole.source-builds/v1/source-build-job-state-changed";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddGitProvidersFeature(new ConfigurationBuilder().Build());

    [Fact]
    public async Task QueueAndClaim_CommitImmutableHints_AndOnlyOneClaimSucceeds()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var service = (await Mediator.Send(SourceBuildTestData.CreateTargetRequest(Data, group.Name).ToCommand()))
            .AssertSuccess();
        var job = Job() with
        {
            WebServiceId = service.WebServiceId,
            ResourceGroupId = group.Id,
        };
        var configuration = SourceBuildConfigurationFactory.Create(
            job.TenantId,
            group.Id,
            "application-build",
            job.SourceRepositoryId,
            job.WebServiceId,
            job.Recipe,
            new ManualSourceBuildConfigurationOrigin(Data.UserId),
            new SourceBuildConfigurationFactory.CreateOptions(job.ConfigurationId, job.CreatedAtUtc));
        await SourceBuildTestData.SeedRepositoryAsync(DbContext, configuration, Data.UserId);
        Assert.IsType<SourceBuildConfiguration>(
            (await Services.GetRequiredService<CreateSourceBuildConfiguration>()(
                new CreateSourceBuildConfigurationCommand(configuration.ToNew(), 1, TestAuditActors.User))).Value);
        var requested = new SourceBuildRequestedEvent(job.Id) { EventCore = EventCore.Create(job.TenantId) };
        Assert.IsType<SourceBuildJob>(
            (await Services.GetRequiredService<QueueSourceBuildJob>()(job, requested, TestAuditActors.User)).Value);
        var claim = Services.GetRequiredService<ClaimQueuedSourceBuildJob>();
        var results = await Task.WhenAll(
            claim(new ClaimSourceBuildJobRequest(job.Id, Guid.NewGuid().ToString("N"))),
            claim(new ClaimSourceBuildJobRequest(job.Id, Guid.NewGuid().ToString("N"))));
        var claimed = Assert.Single(results, result => result is not null);
        Assert.NotNull(claimed!.BuildStartedAtUtc);
        Assert.Null(claimed.BuildFinishedAtUtc);
        Assert.Null(await claim(new ClaimSourceBuildJobRequest(job.Id, "second")));
        var envelopes = await DbContext.OutboxMessages
            .Find(x => x.TenantId == Data.TenantId && x.EventType == EventName)
            .ToListAsync();
        Assert.Equal(2, envelopes.Count);
        Assert.Equal(
            ["Cloning", "Queued"],
            envelopes.Select(envelope => JsonSerializer.Deserialize<SourceBuildJobStateChangedEvent>(
                    envelope.PayloadJson,
                    EventExtensions.SerializerOptions)!.State)
                .Order()
                .ToArray());
        Assert.All(envelopes, envelope => Assert.Equal(job.TenantId, envelope.TenantId));
    }

    [Fact]
    public async Task Claim_OutboxFailureRollsBackClaim()
    {
        var job = Job();
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        await using var provider = FailingOutboxProvider();
        await using var scope = provider.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ClaimQueuedSourceBuildJob>()(
                new ClaimSourceBuildJobRequest(job.Id, "worker")));
        Assert.IsType<QueuedSourceBuild>(
            (await DbContext.SourceBuildJobs.Find(x => x.Id == job.Id).SingleAsync()).State);
        Assert.Equal(
            0,
            await DbContext.OutboxMessages.CountDocumentsAsync(x =>
                x.TenantId == Data.TenantId && x.EventType == EventName));
    }

    [Theory]
    [InlineData(SourceBuildReleaseOutcome.Succeeded, "Succeeded")]
    [InlineData(SourceBuildReleaseOutcome.Failed, "Failed")]
    [InlineData(SourceBuildReleaseOutcome.Superseded, "Failed")]
    public async Task DeploymentCompletion_IsTenantScopedAndDuplicateSafe_AndOmitsFailurePayload(
        SourceBuildReleaseOutcome outcome,
        string state)
    {
        var job = DeployingJob();
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        var completion = new SourceBuildDeploymentCompletion(
            job.TenantId,
            "release-pilot",
            outcome,
            "sensitive failure detail",
            job.UpdatedAtUtc.AddSeconds(1));
        var complete = Services.GetRequiredService<CompleteSourceBuildJobOnDeployment>();
        await complete(
            completion with
            {
                TenantId = ObjectId.GenerateNewId().ToString(),
            });
        Assert.IsType<DeployingSourceBuild>(
            (await DbContext.SourceBuildJobs.Find(x => x.Id == job.Id).SingleAsync()).State);
        await complete(completion);
        await complete(completion);
        var envelope = await DbContext.OutboxMessages
            .Find(x => x.TenantId == Data.TenantId && x.EventType == EventName)
            .SingleAsync();
        Assert.Equal(
            state,
            JsonSerializer.Deserialize<SourceBuildJobStateChangedEvent>(
                envelope.PayloadJson,
                EventExtensions.SerializerOptions)!.State);
        Assert.DoesNotContain("sensitive failure detail", envelope.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("image-pilot", envelope.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeploymentCompletion_RejectsAnUnknownOutcomeAndLeavesTheJob()
    {
        var job = DeployingJob();
        await DbContext.SourceBuildJobs.InsertOneAsync(job);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Services.GetRequiredService<CompleteSourceBuildJobOnDeployment>()(
                new SourceBuildDeploymentCompletion(
                    job.TenantId,
                    "release-pilot",
                    (SourceBuildReleaseOutcome)99,
                    null,
                    job.UpdatedAtUtc.AddSeconds(1))));

        Assert.IsType<DeployingSourceBuild>(
            (await DbContext.SourceBuildJobs.Find(x => x.Id == job.Id).SingleAsync()).State);
    }

    [Fact]
    public async Task DeploymentCompletion_RepeatsItsTransactionWhenTheJobChangesConcurrently()
    {
        var job = DeployingJob();
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        // Another writer, such as the lease renewal, holds the job until its transaction commits.
        await DbContext.SourceBuildJobs.UpdateOneAsync(
            session,
            x => x.Id == job.Id,
            Builders<SourceBuildJob>.Update.Set(
                x => x.Execution,
                new ClaimedSourceBuildExecution("worker", 1, job.UpdatedAtUtc)));

        var completing = Services.GetRequiredService<CompleteSourceBuildJobOnDeployment>()(
            new SourceBuildDeploymentCompletion(
                job.TenantId,
                "release-pilot",
                SourceBuildReleaseOutcome.Superseded,
                null,
                job.UpdatedAtUtc.AddSeconds(1)));
        await Task.WhenAny(completing, Task.Delay(TimeSpan.FromMilliseconds(500)));
        // It keeps trying: an early end would lose the only event of this release.
        Assert.False(completing.IsCompleted);
        await session.CommitTransactionAsync();
        await completing.WaitAsync(TimeSpan.FromSeconds(30));

        var ended = await DbContext.SourceBuildJobs.Find(x => x.Id == job.Id).SingleAsync();
        Assert.Equal("ReleaseSuperseded", Assert.IsType<FailedSourceBuild>(ended.State).Code);
        // The repeated read kept the other writer's change.
        Assert.IsType<ClaimedSourceBuildExecution>(ended.Execution);
    }

    [Fact]
    public async Task DeploymentCompletion_OutboxFailureRollsBackTerminalState()
    {
        var job = DeployingJob();
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        await using var provider = FailingOutboxProvider();
        await using var scope = provider.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<CompleteSourceBuildJobOnDeployment>()(
                new SourceBuildDeploymentCompletion(
                    job.TenantId,
                    "release-pilot",
                    SourceBuildReleaseOutcome.Succeeded,
                    null,
                    job.UpdatedAtUtc.AddSeconds(1))));
        Assert.IsType<DeployingSourceBuild>(
            (await DbContext.SourceBuildJobs.Find(x => x.Id == job.Id).SingleAsync()).State);
        Assert.Equal(
            0,
            await DbContext.OutboxMessages.CountDocumentsAsync(x =>
                x.TenantId == Data.TenantId && x.EventType == EventName));
    }

    [Fact]
    public async Task Progress_StoresWhenTheBuildEnded()
    {
        var current = Job().StartCloning(DateTime.UtcNow.AddMinutes(-1)) with
        {
            Execution = new ClaimedSourceBuildExecution("worker", 1, DateTime.UtcNow.AddMinutes(2)),
        };
        await DbContext.SourceBuildJobs.InsertOneAsync(current);
        var failed = current.Fail(
            SourceBuildPhase.Cloning,
            "test",
            "No such branch.",
            new DateTime(2026, 12, 26, 8, 0, 0, DateTimeKind.Utc));

        Assert.True(await Services.GetRequiredService<TryPersistSourceBuildJob>()(current, failed));

        var stored = await DbContext.SourceBuildJobs.Find(x => x.Id == current.Id).SingleAsync();
        Assert.Equal(failed.BuildFinishedAtUtc, stored.BuildFinishedAtUtc);
        Assert.NotNull(stored.BuildStartedAtUtc);
    }

    [Fact]
    public async Task ProgressCas_CommitsStateAndSanitizedOutbox_AndRejectsStaleReplacement()
    {
        var current = Job().StartCloning(DateTime.UtcNow.AddMinutes(-1)) with
        {
            Execution = new ClaimedSourceBuildExecution("worker", 1, DateTime.UtcNow.AddMinutes(2)),
        };
        await DbContext.SourceBuildJobs.InsertOneAsync(current);
        var next = current.StartAnalyzing(current.UpdatedAtUtc.AddSeconds(1));
        using (TraceContext.Push(TraceContext.Create("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "correlation-pilot")))
        {
            Assert.True(await Services.GetRequiredService<TryPersistSourceBuildJob>()(current, next));
        }

        Assert.False(
            await Services.GetRequiredService<TryPersistSourceBuildJob>()(
                current,
                current.Fail(
                    SourceBuildPhase.Cloning,
                    "test",
                    "sensitive failure detail",
                    next.UpdatedAtUtc.AddSeconds(1))));
        var foreign = current with
        {
            TenantId = ObjectId.GenerateNewId().ToString(),
        };
        Assert.False(
            await Services.GetRequiredService<TryPersistSourceBuildJob>()(
                foreign,
                foreign.StartAnalyzing(next.UpdatedAtUtc.AddSeconds(1))));

        Assert.IsType<AnalyzingSourceBuild>(
            (await DbContext.SourceBuildJobs.Find(x => x.Id == current.Id).SingleAsync()).State);
        var envelope = await DbContext.OutboxMessages
            .Find(x => x.TenantId == Data.TenantId && x.EventType == EventName)
            .SingleAsync();
        Assert.Equal(current.TenantId, envelope.TenantId);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", envelope.TraceId);
        Assert.Equal("correlation-pilot", envelope.CorrelationId);
        var message = JsonSerializer.Deserialize<SourceBuildJobStateChangedEvent>(
            envelope.PayloadJson,
            EventExtensions.SerializerOptions)!;
        Assert.Equal(next.Id, message.BuildJobId);
        Assert.Equal(next.WebServiceId, message.WebServiceId);
        Assert.Equal("Analyzing", message.State);
        Assert.Equal(next.UpdatedAtUtc, message.UpdatedAtUtc);
        Assert.Equal(next.ResourceGroupId, message.ResourceGroupId);
        Assert.DoesNotContain("FROM scratch", envelope.PayloadJson, StringComparison.Ordinal);
        var notices = new List<RealtimeChange>();
        var consumer = new NotifySourceBuildStateChangedConsumer((change, _) =>
        {
            notices.Add(change);
            return Task.CompletedTask;
        });
        await consumer.HandleAsync(message);
        await consumer.HandleAsync(message);
        // The job's stored group addresses the hint, also after its WebService and registration are gone.
        Assert.All(
            notices,
            notice => Assert.Equal(
                new RealtimeChange("source-builds", next.TenantId, next.WebServiceId, next.ResourceGroupId),
                notice));
    }

    [Fact]
    public async Task ProgressCas_OutboxFailureRollsBackStateAndOutbox()
    {
        var current = Job().StartCloning(DateTime.UtcNow.AddMinutes(-1)) with
        {
            Execution = new ClaimedSourceBuildExecution("worker", 1, DateTime.UtcNow.AddMinutes(2)),
        };
        await DbContext.SourceBuildJobs.InsertOneAsync(current);
        await using var provider = FailingOutboxProvider();
        await using var scope = provider.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<TryPersistSourceBuildJob>()(
                current,
                current.StartAnalyzing(current.UpdatedAtUtc.AddSeconds(1))));

        Assert.IsType<CloningSourceBuild>(
            (await DbContext.SourceBuildJobs.Find(x => x.Id == current.Id).SingleAsync()).State);
        Assert.Equal(
            0,
            await DbContext.OutboxMessages.CountDocumentsAsync(x =>
                x.TenantId == Data.TenantId && x.EventType == EventName));
    }

    private ServiceProvider FailingOutboxProvider()
    {
        var registrations = new ServiceCollection().AddLogging()
            .AddSingleton(Fixture.Client)
            .AddSingleton(Fixture.Database)
            .AddSingleton<MongoRunTransaction>();
        registrations.AddSingleton<StoreOutboxWrites>(async (
            session, writes,
            ct) =>
        {
            await Fixture.StoreOutboxWrites(session, writes, ct);
            throw new InvalidOperationException("Injected outbox failure.");
        });
        registrations.AddAuditFeature(new ConfigurationBuilder().Build());
        registrations.AddSourceBuildsFeature(new ConfigurationBuilder().Build());
        return registrations.BuildServiceProvider();
    }

    private SourceBuildJob Job() => SourceBuildJobFactory.CreateManual(
        Data.TenantId,
        "resource-group",
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        "main",
        "abc123",
        new SourceBuildInputVersion(1, 1, 1),
        new SourceBuildRecipe("FROM scratch"),
        Data.UserId,
        null,
        new SourceBuildJobFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow.AddMinutes(-2)));

    private SourceBuildJob DeployingJob()
    {
        var job = Job();
        var now = job.UpdatedAtUtc;
        return job.StartCloning(now.AddSeconds(1))
            .StartAnalyzing(now.AddSeconds(2))
            .StartBuilding(now.AddSeconds(3))
            .StartPushing(SourceBuildArtifactFactory.Create("image-pilot", "digest-pilot"), now.AddSeconds(4))
            .StartDeploying(
                SourceBuildArtifactFactory.Create("image-pilot", "digest-pilot"),
                "release-pilot",
                now.AddSeconds(5));
    }
}
