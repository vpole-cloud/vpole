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
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitProviders.Contracts;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Application.Configurations;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.SourceBuilds.Events;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.SourceBuilds;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class SourceBuildConfigurationOutboxTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string EventName = "pole.source-builds/v1/source-build-configuration-changed";

    [Fact]
    public async Task CrudEmitsOnlyAcceptedChangesAndPreservesRevisionCas()
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        var configuration = Configuration();
        var create = scope.ServiceProvider.GetRequiredService<CreateSourceBuildConfiguration>();
        Assert.IsType<SourceBuildConfiguration>(
            (await create(new CreateSourceBuildConfigurationCommand(configuration.ToNew(), 1, TestAuditActors.User)))
            .Value);
        Assert.IsType<SourceBuildConfigurationNameConflict>(
            (await create(
                new CreateSourceBuildConfigurationCommand(
                    (configuration with { Id = ObjectId.GenerateNewId().ToString() }).ToNew(),
                    1,
                    TestAuditActors.User))).Value);
        var stored = await DbContext.SourceBuildConfigurations.Find(row => row.Id == configuration.Id).SingleAsync();
        var update = scope.ServiceProvider.GetRequiredService<UpdateSourceBuildConfiguration>();
        Assert.IsType<SourceBuildConfiguration>(
            (await update(
                new UpdateSourceBuildConfigurationCommand(
                    stored,
                    stored.Recipe,
                    stored.UpdatedAtUtc,
                    TestAuditActors.User))).Value);
        var next = Assert.IsType<SourceBuildConfiguration>(
            (await update(
                new UpdateSourceBuildConfigurationCommand(
                    stored,
                    stored.Recipe with
                    {
                        Dockerfile = "private-recipe-content",
                    },
                    stored.UpdatedAtUtc.AddSeconds(1),
                    TestAuditActors.User))).Value);
        Assert.IsType<SourceBuildConfigurationUpdateConflict>(
            (await update(
                new UpdateSourceBuildConfigurationCommand(
                    stored,
                    stored.Recipe,
                    next.UpdatedAtUtc.AddSeconds(1),
                    TestAuditActors.User))).Value);
        var delete = scope.ServiceProvider.GetRequiredService<DeleteSourceBuildConfiguration>();
        Assert.IsType<SourceBuildConfigurationRemovalRecorded>(
            (await delete(configuration.TenantId, configuration.Id, TestAuditActors.User)).Value);
        Assert.IsType<SourceBuildConfigurationNotFound>(
            (await delete(configuration.TenantId, configuration.Id, TestAuditActors.User)).Value);
        var rows = await DbContext.OutboxMessages
            .Find(row => row.TenantId == Data.TenantId && row.EventType == EventName)
            .ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(
            rows,
            row =>
            {
                var message = JsonSerializer.Deserialize<SourceBuildConfigurationChangedEvent>(
                    row.PayloadJson,
                    EventExtensions.SerializerOptions)!;
                Assert.Equal(configuration.WebServiceId, message.WebServiceId);
                Assert.Equal(configuration.TenantId, message.EventCore.TenantId);
                Assert.DoesNotContain("private-recipe-content", row.PayloadJson);
            });
    }

    [Fact]
    public async Task CleanupIsTenantScopedRetainsHistoryAndRepeatedEmptyCleanupIsQuiet()
    {
        var configuration = Configuration();
        var foreign = configuration with
        {
            Id = ObjectId.GenerateNewId().ToString(),
            TenantId = ObjectId.GenerateNewId().ToString(),
        };
        await DbContext.SourceBuildConfigurations.InsertManyAsync([configuration, foreign]);
        var job = SourceBuildJobFactory.CreateManual(
            configuration.TenantId,
            "resource-group",
            configuration.Id,
            configuration.SourceRepositoryId,
            configuration.WebServiceId,
            "main",
            "commit",
            new SourceBuildInputVersion(1, 1, 1),
            configuration.Recipe,
            Data.UserId,
            null,
            new SourceBuildJobFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await DbContext.SourceBuildJobs.InsertOneAsync(job);
        var cleanup = Services.GetRequiredService<CleanupSourceBuildConfigurations>();
        await cleanup(configuration.TenantId, configuration.WebServiceId);
        await cleanup(configuration.TenantId, configuration.WebServiceId);
        Assert.False(
            await DbContext.SourceBuildConfigurations
                .Find(item => item.TenantId == configuration.TenantId && item.Id == configuration.Id)
                .AnyAsync());
        Assert.Equal(
            foreign.Id,
            (await DbContext.SourceBuildConfigurations
                .Find(item => item.TenantId == foreign.TenantId && item.Id == foreign.Id)
                .SingleAsync()).Id);
        Assert.Equal(1, await DbContext.SourceBuildJobs.CountDocumentsAsync(row => row.Id == job.Id));
        Assert.Equal(1, await DbContext.CountOutboxMessagesAsync(Data.TenantId, EventName));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("cleanup")]
    public async Task OutboxFailureRollsBackAcceptedConfigurationMutation(string mutation)
    {
        var configuration = Configuration();
        if (mutation != "create")
            await DbContext.SourceBuildConfigurations.InsertOneAsync(configuration);
        var before = await DbContext.SourceBuildConfigurations
            .Find(row => row.Id == configuration.Id)
            .SingleOrDefaultAsync();
        await using var provider = Provider(fail: true);
        await using var scope = provider.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => mutation switch
        {
            "update" => scope.ServiceProvider.GetRequiredService<UpdateSourceBuildConfiguration>()(
                new UpdateSourceBuildConfigurationCommand(
                    before!,
                    configuration.Recipe with
                    {
                        Dockerfile = "changed",
                    },
                    configuration.UpdatedAtUtc.AddSeconds(1),
                    TestAuditActors.User)),
            "delete" => scope.ServiceProvider.GetRequiredService<DeleteSourceBuildConfiguration>()(
                configuration.TenantId,
                configuration.Id,
                TestAuditActors.User),
            "cleanup" => scope.ServiceProvider.GetRequiredService<CleanupSourceBuildConfigurations>()(
                configuration.TenantId,
                configuration.WebServiceId),
            _ => scope.ServiceProvider.GetRequiredService<CreateSourceBuildConfiguration>()(
                new CreateSourceBuildConfigurationCommand(configuration.ToNew(), 1, TestAuditActors.User)),
        });
        var after = await DbContext.SourceBuildConfigurations
            .Find(row => row.Id == configuration.Id)
            .SingleOrDefaultAsync();
        Assert.Equal(before?.UpdatedAtUtc, after?.UpdatedAtUtc);
        Assert.Equal(before?.Recipe.Dockerfile, after?.Recipe.Dockerfile);
        Assert.Equal(before?.Id, after?.Id);
        Assert.Equal(0, await DbContext.CountOutboxMessagesAsync(Data.TenantId, EventName));
    }

    private ServiceProvider Provider(bool fail = false)
    {
        var services = new ServiceCollection().AddSingleton(Fixture.Database)
            .AddSingleton(Fixture.Client)
            .AddSingleton<MongoRunTransaction>();
        services.AddSingleton(Services.GetRequiredService<IGitOpsMutations>());
        services.AddSingleton<FenceSourceRepository>((
            _, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<FenceSourceRepositoryOutcome>(new SourceRepositoryFenced());
        });
        services.AddSingleton<LoadSourceBuildTarget>((
            request, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<LoadSourceBuildTargetOutcome>(
                new SourceBuildWebServiceNotFound(request.WebServiceId));
        });
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddSourceBuildsFeature(new ConfigurationBuilder().Build());
        services.AddSingleton<AdmitSourceBuildWebService>((
            request, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult<AdmitSourceBuildWebServiceOutcome>(
                new SourceBuildWebServiceAdmitted("resource-group"));
        });
        services.AddSingleton<StoreOutboxWrites>(async (
            session, writes,
            ct) =>
        {
            await Fixture.StoreOutboxWrites(session, writes, ct);
            if (fail)
                throw new InvalidOperationException("Injected outbox failure.");
        });
        return services.BuildServiceProvider();
    }

    private SourceBuildConfiguration Configuration() => SourceBuildConfigurationFactory.Create(
        Data.TenantId,
        "resource-group",
        "application-build",
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        new SourceBuildRecipe("FROM scratch"),
        new ManualSourceBuildConfigurationOrigin(Data.UserId),
        new SourceBuildConfigurationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
}
