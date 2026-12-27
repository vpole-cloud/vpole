// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Postgres.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class SeaweedFSCommandParityTests(
    MongoReplicaSetFixture fixture
) : SeaweedFSCommandTestBase(fixture)
{
    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, false, false)]
    [InlineData(SeaweedFSMode.SingleNode, false, true)]
    [InlineData(SeaweedFSMode.Replicated, false, false)]
    [InlineData(SeaweedFSMode.Replicated, true, false)]
    public async Task Creation_ends_in_the_same_state(
        SeaweedFSMode mode,
        bool existingPostgres,
        bool ingress)
    {
        if (ingress)
            await UseIngressAsync();
        var cluster = existingPostgres ? await SeedMetadataClusterAsync(Metadata) : null;
        var metadata = existingPostgres ? Metadata : null;
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration(mode, metadata))).Status);
        var usage = await UsageAsync();

        Saved(await SendAsync(Creation(mode, metadata)));

        await AssertSameStateAsync();
        Assert.Equal(Twice(usage), await UsageAsync());
        var placement = await PlacementAsync(Declared);
        Assert.Equal(ingress ? "apps.example.test" : null, placement.ResolvedPlacement.Ingress?.PublicBaseDomain);
        Assert.Equal(mode == SeaweedFSMode.Replicated ? 3 : 1, placement.FixedReplicas);
        Assert.Equal(2, placement.ResourceRevision);
        Assert.Equal(existingPostgres ? [cluster!.Id, cluster.Id] : [], await ClaimedClustersAsync());
    }

    [Fact]
    public async Task Changed_tags_end_in_the_same_state()
    {
        await Apply(Declaration());
        Saved(await SendAsync(Creation()));
        var usage = await UsageAsync();

        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(Declaration(tag: "changed"), commit: "changed")).Status);
        Saved(await SendAsync(new ConfigureSeaweedFS(Data.TenantId, Requested, ["changed"])));

        await AssertSameStateAsync();
        Assert.Equal(usage, await UsageAsync());
        Assert.Equal(["changed"], (await InstanceAsync(Requested)).Tags);
        Assert.Equal(3, (await PlacementAsync(Requested)).ResourceRevision);
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation(name: Declared)));
        var before = await CountsAsync();

        Assert.IsType<SeaweedFSServiceNameAlreadyExists>(Refused(await SendAsync(Creation(name: Declared))));
        await AssertBlockedAsync(await Apply(Declaration()), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
    }

    [Theory]
    [InlineData("MemoryMi")]
    [InlineData("StorageGb")]
    public async Task An_exhausted_quota_is_refused(string quota)
    {
        await ApplyGroupsAsync();
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                QuotaDomainFactory.CreatePolicy(
                    Data.TenantId,
                    QuotaDelta.From(new QuotaKey(quota), 1),
                    DateTime.UtcNow));

        var error = Assert.IsType<QuotaExecutionError>(Refused(await SendAsync(Creation())));
        Assert.Equal(
            quota,
            Assert.IsType<QuotaExceeded>(Assert.IsType<QuotaReservationError>(error.Value).Value).Quota.Value);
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
            await ComputeProfiles.UpdateOneAsync(
                item => item.Id == TestData.DefaultComputeProfileId,
                Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        else
            await DbContext.StorageProfiles.UpdateOneAsync(
                item => item.Id == NamedCatalogTestData.SeaweedFSStorageProfileId,
                Builders<StorageProfile>.Update.Set(item => item.IsEnabled, false));

        Assert.Equal(
            compute
                ? new SeaweedFSReferenceUnavailable(SeaweedFSReference.ComputeProfile, NamedCatalogTestData.ProfileName)
                : new SeaweedFSReferenceUnavailable(SeaweedFSReference.StorageProfile, "seaweedfs-storage"),
            Refused(await SendAsync(Creation())));
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Declaration())).Status);

        await AssertNothingCreatedAsync();
    }

    [Fact]
    public async Task A_compute_profile_with_a_runtime_class_is_refused()
    {
        await ApplyGroupsAsync();
        var profile = await ComputeProfiles.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        await ComputeProfiles.UpdateOneAsync(
            item => item.Id == profile.Id,
            Builders<ComputeProfile>.Update.Set(
                item => item.TargetMappings,
                profile.TargetMappings.ConvertAll(mapping => mapping with { RuntimeClassName = "kata" })));

        Assert.IsType<SeaweedFSRuntimeClassUnsupported>(Refused(await SendAsync(Creation())));
        await AssertBlockedAsync(await Apply(Declaration()), "RuntimeClassUnsupported");

        await AssertNothingCreatedAsync();
    }

    /// <summary>
    ///     The user's command is one transaction, so it leaves nothing. Git has prepared the instance before its Configure
    ///     operation claims the database, and that operation leaves it inactive.
    /// </summary>
    [Fact]
    public async Task An_ineligible_metadata_cluster_is_refused()
    {
        await ApplyGroupsAsync();
        await SeedMetadataClusterAsync(Metadata, PostgresReplicationMode.Asynchronous);
        var before = await CountsAsync();

        Assert.Equal(
            new PostgresManagedDatabaseIneligible(PostgresManagedDatabaseIneligibility.SynchronousHaRequired),
            Refused(await SendAsync(Creation(SeaweedFSMode.Replicated, Metadata))));
        Assert.Equal(before, await CountsAsync());
        Assert.All(await UsageAsync(), item => Assert.Equal(0, item.Value));

        await AssertBlockedAsync(
            await Apply(Declaration(SeaweedFSMode.Replicated, Metadata)),
            "MetadataPostgresIneligible");
        Assert.IsType<PreparedSeaweedFSLifecycle>((await InstanceAsync(Declared)).Lifecycle);
        Assert.Empty(await ClaimedClustersAsync());
    }

    private IMongoCollection<ComputeProfile> ComputeProfiles =>
        Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
}
