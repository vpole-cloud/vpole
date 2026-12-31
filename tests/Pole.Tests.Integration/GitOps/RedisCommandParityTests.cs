// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class RedisCommandParityTests(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    private protected override ComparedResource Resource { get; } = new(
        "RedisService",
        "RedisServices",
        "pole.redis/",
        "pole/redis.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_ends_in_the_same_state(bool ingress)
    {
        if (ingress)
            await UseIngressAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);

        var usage = await UsageAsync();

        Saved(await SendAsync(Creation()));

        await AssertSameStateAsync();
        Assert.Equal(Twice(usage), await UsageAsync());
        var placement = await PlacementAsync(Declared);
        Assert.Equal(ingress ? "apps.example.test" : null, placement.ResolvedPlacement.Ingress?.PublicBaseDomain);
        Assert.Equal(2, placement.ResourceRevision);
    }

    [Fact]
    public async Task Changed_tags_and_compute_end_in_the_same_state()
    {
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var small = await profiles.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        await profiles.InsertOneAsync(
            small with
            {
                Id = Id(),
                TechnicalName = "large",
                DisplayName = "Large",
                IsDefault = false,
                Resources = ComputeProfileResourceRequirements.Create(
                    ComputeProfileResourceQuantity.Create(900, 1024),
                    ComputeProfileResourceQuantity.Create(1800, 2048)),
            });
        await Apply(Declaration());
        Saved(await SendAsync(Creation()));
        var before = await UsageAsync();

        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(Declaration("large", "changed"), commit: "changed")).Status);
        var declared = await UsageAsync();
        Saved(
            await SendAsync(
                Change(
                    new UpdateRedisServiceRequestBody(["changed"], new UpdateRedisServicePlacement("large")),
                    await ETagAsync())));

        await AssertSameStateAsync();
        var requested = await UsageAsync();
        Assert.True(declared[CpuQuota.QuotaKey.Value] > before[CpuQuota.QuotaKey.Value]);
        Assert.Equal(
            declared.ToDictionary(item => item.Key, item => item.Value - before[item.Key]),
            requested.ToDictionary(item => item.Key, item => item.Value - declared[item.Key]));
        var placement = await PlacementAsync(Requested);
        Assert.Equal(900, placement.ResolvedPlacement.Compute.Requests.CpuMillis);
        Assert.Equal(3, placement.ResourceRevision);
    }

    /// <summary>Storage is fixed: a user is refused, and Git plans a replacement that somebody has to approve.</summary>
    [Fact]
    public async Task Changed_storage_leaves_the_service_as_it_is()
    {
        await Apply(Declaration());
        Saved(await SendAsync(Creation()));
        var before = await CountsAsync();

        var larger = Declaration()
            .Select(file => file with
            {
                Content = file.Content.Replace("sizeGb: 4", "sizeGb: 5", StringComparison.Ordinal)
            })
            .ToArray();
        Assert.NotEqual(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(larger, commit: "larger")).Status);
        Assert.IsType<RedisStorageResizeUnsupported>(
            Refused(
                await SendAsync(
                    Change(
                        new UpdateRedisServiceRequestBody(
                            ["production", "cache"],
                            Storage: new RedisStorageSpec(5, "redis-storage"))))));

        Assert.Equal(before, await CountsAsync());
        await AssertSameStateAsync();
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();

        Assert.IsType<RedisServiceNameAlreadyExists>(Refused(await SendAsync(Creation(Declared))));
        await AssertBlockedAsync(await Apply(Declaration()), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task An_exhausted_quota_is_refused()
    {
        await ApplyGroupsAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.Create([new QuotaValue(RamQuota.QuotaKey, 1)]),
                    DateTime.UtcNow));

        Assert.IsType<QuotaExecutionError>(Refused(await SendAsync(Creation())));
        await AssertBlockedAsync(await Apply(Declaration()), "QuotaUnavailable");

        await AssertNothingCreatedAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disabled_profile_is_refused(bool compute)
    {
        await ApplyGroupsAsync();
        if (compute)
            await Fixture.Database
                .GetCollection<ComputeProfile>("ComputeProfiles")
                .UpdateOneAsync(
                    item => item.Id == TestData.DefaultComputeProfileId,
                    Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        else
            await DbContext.StorageProfiles.UpdateOneAsync(
                item => item.Id == NamedCatalogTestData.RedisStorageProfileId,
                Builders<StorageProfile>.Update.Set(item => item.IsEnabled, false));

        Assert.Equal(
            compute
                ? new RedisReferenceUnavailable(RedisReference.ComputeProfile, NamedCatalogTestData.ProfileName)
                : new RedisReferenceUnavailable(RedisReference.StorageProfile, "redis-storage"),
            Refused(await SendAsync(Creation())));
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Declaration())).Status);

        await AssertNothingCreatedAsync();
    }

    private static CreateRedis Creation(IntegrationTestData data, string name) => new(
        data.TenantId,
        name,
        "redis-group",
        new RedisStorageSpec(4, "redis-storage"),
        ["production", "cache"],
        new RedisPlacementSpec(NamedCatalogTestData.ProfileName, "private-cache"));

    /// <summary>What the endpoint sends for a change of the user's service.</summary>
    private ConfigureRedis Change(UpdateRedisServiceRequestBody body, string? ifMatch = null) =>
        new UpdateRedisServiceRequest(Requested, body, Data.TenantId, ifMatch).ToCommand();

    /// <summary>
    ///     Git removes a declared connection by an operation of its own and waits for its cleanup; a user removes it with
    ///     the service. After that cleanup both services must be in the same state.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deletion_ends_in_the_same_state(bool connected)
    {
        ManifestFile[] files = connected ? [.. Declaration(), DeclaredConnection()] : Declaration();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Saved(await SendAsync(Creation()));
        if (connected)
            await ConnectAsync(Requested, "manual");

        var run = await RemoveFromRepositoryAsync(files, "ResourceGroup", "IsolationScope");
        if (connected)
        {
            await CleanUpConnectionsAsync(Declared);
            await ResumeConnectionLifecycleAsync(run);
        }

        var confirmation = (await DeletionAsync()).Confirmation;
        Assert.Equal(connected, confirmation is not null);
        Saved(await SendAsync(new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: confirmation)));

        await AssertSameStateAsync();
        // Both services keep their volume until their erasure.
        Assert.All(
            await UsageAsync(),
            item => Assert.Equal(item.Key == StorageQuota.QuotaKey.Value ? 2 * 4 : 0, item.Value));
        Assert.All(
            await RedisResources.Find(FilterDefinition<Redis>.Empty).ToListAsync(),
            redis => Assert.IsType<DeletingRedisLifecycle>(redis.Lifecycle));
        // The run also removes the connection that the repository declared. The other one waits for a restore.
        var connections = await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync();
        Assert.Equal(connected ? ["manual"] : [], connections.Select(item => item.Name));
        Assert.All(connections, item => Assert.IsType<SuspendedResourceConnection>(item.Lifecycle));
    }

    /// <summary>Both ends of this connection are the deleted service, so one restore has to bring back both.</summary>
    [Fact]
    public async Task A_restore_opens_the_connections_again_and_an_erasure_deletes_them()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        await ConnectAsync(Requested, "first");
        var original = await ConnectionAsync();

        await DeleteAsync();
        var deadline = Assert.IsType<DeletingRedisLifecycle>(
                (await RedisResources.Find(item => item.Name == Requested).SingleAsync()).Lifecycle)
            .DeletionDeadlineUtc;
        var suspended = Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.Equal(
            (deadline, deadline),
            (suspended.SourceRestorableUntilUtc, suspended.DestinationRestorableUntilUtc));

        var restored = Assert.IsType<RedisSaved>(
            Assert.IsType<RedisCommandOutcome>((await SendAsync(new RestoreRedis(Data.TenantId, Requested))).Value)
                .Value);
        Assert.Equal((0, 0), (restored.LostConnections!.Visible.Count, restored.LostConnections.HiddenCount));
        var opened = await ConnectionAsync();
        Assert.Equal(original.Id, opened.Id);
        Assert.Equal(
            Assert.IsType<ActiveResourceConnection>(original.Lifecycle).Target.Snapshot,
            Assert.IsType<ActiveResourceConnection>(opened.Lifecycle).Target.Snapshot);

        await DeleteAsync();
        await EraseAsync();
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    /// <summary>A deleted service keeps its placement, so only its owner can say that nothing may start at it.</summary>
    [Fact]
    public async Task A_deleted_service_starts_no_new_connection_and_an_open_one_does_not_stop_its_erasure()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        Saved(await SendAsync(Creation("other")));
        await ConnectAsync(Requested, "first", "other");
        var open = await ConnectionAsync();
        await DeleteAsync();

        Assert.IsType<ConnectionPlacementDeleting>(
            Assert.IsType<ResourceConnectionCommandError>(
                    (await Services.SendAsUserAsync(
                        Data,
                        new CreateResourceConnection(
                            Data.TenantId,
                            "late",
                            new ResourceReference("RedisService", Requested),
                            new ResourceReference("RedisService", "other"),
                            RedisConnectionEndpoints.Redis.Id))).Value)
                .Value);

        await Connections.ReplaceOneAsync(item => item.Id == open.Id, open);
        await EraseAsync();
        Assert.IsType<PurgingRedisLifecycle>(
            (await RedisResources.Find(item => item.Name == Requested).SingleAsync()).Lifecycle);
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    private async Task EraseAsync()
    {
        Saved(await SendAsync(new EraseRedis(Data.TenantId, Requested)));
        using var scope = Services.CreateScope();
        await ActivatorUtilities.CreateInstance<RedisRetentionJob>(scope.ServiceProvider)
            .ProcessAsync(CancellationToken.None);
    }

    private async Task DeleteAsync() => Saved(
        await SendAsync(
            new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: (await DeletionAsync()).Confirmation)));

    private Task<ResourceConnection> ConnectionAsync() =>
        Connections.Find(FilterDefinition<ResourceConnection>.Empty).SingleAsync();

    [Fact]
    public async Task A_user_deletes_only_the_connections_that_they_confirmed()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        await ConnectAsync(Requested, "first");
        var first = await DeletionAsync();
        await ConnectAsync(Requested, "second");
        var both = await DeletionAsync();
        var before = await CountsAsync();
        var usage = await UsageAsync();

        foreach (var outdated in new[] { null, first.Confirmation, "invented" })
            Assert.IsType<RedisConnectionsNotConfirmed>(
                Refused(await SendAsync(new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: outdated))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
        Assert.Equal(["first", "second"], both.Visible.Select(item => item.Name));
        Assert.All(
            both.Visible,
            item => Assert.Equal((Requested, Requested), (item.Source.Name, item.Destination.Name)));
        Assert.Equal(0, both.HiddenCount);
        Saved(await SendAsync(new DeleteRedis(Data.TenantId, Requested, ConfirmedConnections: both.Confirmation)));
    }

    private static ManifestFile DeclaredConnection() => new(
        "connection.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: ResourceConnection
          metadata:
            name: declared
          spec:
            source: { kind: RedisService, name: {{Declared}} }
            destination: { kind: RedisService, name: {{Declared}} }
            endpoint: {{RedisConnectionEndpoints.Redis.Id}}
          """);

    /// <summary>A user connects the service to itself: the smallest connection that its deletion must remove.</summary>
    private Task ConnectAsync(
        string service,
        string name,
        string? destination = null) => Services.ConnectAsync(
        Data,
        name,
        new ResourceReference("RedisService", service),
        new ResourceReference("RedisService", destination ?? service),
        RedisConnectionEndpoints.Redis.Id);

    private async Task<ResourceDeletionConnections> DeletionAsync() => Assert.IsType<ResourceDeletionConnections>(
        Assert.IsType<GetRedisServiceDeletionOutcome>(
                (await SendAsync(new GetRedisServiceDeletionRequest(Requested, Data.TenantId))).Value)
            .Value);

    private async Task<string> ETagAsync()
    {
        var redis = await RedisResources.Find(item => item.Name == Requested).SingleAsync();
        return $"\"{redis.Id}.{redis.Revision}\"";
    }

    private CreateRedis Creation(string name = Requested) => Creation(Data, name);

    private static ManifestFile[] Declaration(string compute = NamedCatalogTestData.ProfileName, string? tag = null) =>
        RedisSnapshot()
            .Select(file => file with
            {
                Content = file.Content
                    .Replace("name: cache\n", $"name: {Declared}\n", StringComparison.Ordinal)
                    .Replace($"computeProfile: {NamedCatalogTestData.ProfileName}", $"computeProfile: {compute}")
                    .Replace("[production, cache]", tag is null ? "[production, cache]" : $"[{tag}]"),
            })
            .ToArray();

    /// <summary>The group and scope that both services use, without the service.</summary>
    private async Task ApplyGroupsAsync()
    {
        var groups = RedisSnapshot()
            .Select(file => file with
            {
                Content = file.Content[(file.Content.IndexOf("---", StringComparison.Ordinal) + 4)..]
            })
            .ToArray();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(groups, commit: "groups")).Status);
    }

    private static void Saved(MediatorResult<RedisCommandOutcome> result)
    {
        if (Assert.IsType<RedisCommandOutcome>(result.Value).Value is RedisCommandError error)
            Assert.Fail($"The command was refused: {Reason(error.Value!)}");

        static object Reason(object refused) => refused is System.Runtime.CompilerServices.IUnion { Value: { } inner }
            ? Reason(inner)
            : refused;
    }

    private static object Refused(MediatorResult<RedisCommandOutcome> result) => Assert
        .IsType<RedisCommandError>(Assert.IsType<RedisCommandOutcome>(result.Value).Value)
        .Value!;
}
