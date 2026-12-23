// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.StorageProfiles.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A declaration keeps the ID of an accepted name for good, so a name that it could not select must stay free to
///     mean the profile that is created later. Web services are covered by <see cref="DeclarativePipelineCoreGlobalTests" />.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class ProfileNameBindingTests(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    [Theory]
    [InlineData("pole/function-app")]
    [InlineData("pole/postgresql")]
    [InlineData("pole/redis")]
    [InlineData("pole/seaweedfs")]
    public async Task Compute_profile_recreated_after_a_blocked_run_is_selected(string resourceType)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        await profiles.UpdateOneAsync(
            item => item.Id == TestData.DefaultComputeProfileId,
            Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        var files = SnapshotOf(resourceType);
        await AssertBlockedWithoutPlacementAsync(files, resourceType);

        var closed = await profiles.FindOneAndDeleteAsync(item => item.Id == TestData.DefaultComputeProfileId);
        var recreated = closed with { Id = Id(), IsEnabled = true };
        await profiles.InsertOneAsync(recreated);
        await Apply(files);

        Assert.Equal(recreated.Id, (await PlacementAsync(resourceType)).Compute.ComputeProfileId);
    }

    [Theory]
    [InlineData("pole/postgresql", NamedCatalogTestData.PostgresStorageProfileId)]
    [InlineData("pole/redis", NamedCatalogTestData.RedisStorageProfileId)]
    [InlineData("pole/seaweedfs", NamedCatalogTestData.SeaweedFSStorageProfileId)]
    public async Task Storage_profile_recreated_after_a_blocked_run_is_selected(string resourceType, string profileId)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await DbContext.StorageProfiles.UpdateOneAsync(
            item => item.Id == profileId,
            Builders<StorageProfile>.Update.Set(item => item.IsEnabled, false));
        var files = SnapshotOf(resourceType);
        await AssertBlockedWithoutPlacementAsync(files, resourceType);

        var closed = await DbContext.StorageProfiles.FindOneAndDeleteAsync(item => item.Id == profileId);
        var recreated = closed with { Id = Id(), IsEnabled = true };
        await DbContext.StorageProfiles.InsertOneAsync(recreated);
        await Apply(files);

        Assert.Equal(recreated.Id, (await PlacementAsync(resourceType)).Storage!.StorageProfileId);
    }

    [Theory]
    [InlineData("pole/function-app")]
    [InlineData("pole/postgresql")]
    [InlineData("pole/redis")]
    public async Task Switch_of_only_the_compute_profile_is_applied(string resourceType)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SnapshotOf(resourceType);
        var created = await Apply(files);
        if (resourceType == "pole/postgresql")
        {
            await Supply("initial-private-value");
            created = await Apply(files);
        }

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, created.Status);
        // A function accepts a new revision only after the previous rollout has ended.
        if (resourceType == "pole/function-app")
            await FailFunctionRuntime(await CurrentFunction());
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var small = await profiles.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        var large = small with { Id = Id(), TechnicalName = "large", IsDefault = false };
        await profiles.InsertOneAsync(large);
        var switched = files.Select(file => file with
            {
                Content = file.Content.Replace(
                    $"computeProfile: {NamedCatalogTestData.ProfileName}",
                    "computeProfile: large",
                    StringComparison.Ordinal),
            })
            .ToArray();
        Assert.NotEqual(files, switched);

        var result = await Apply(switched);

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.Equal(large.Id, (await PlacementAsync(resourceType)).Compute.ComputeProfileId);
    }

    private ManifestFile[] SnapshotOf(string resourceType) => resourceType switch
    {
        "pole/function-app" => FunctionSnapshot(),
        "pole/postgresql" => PostgresSnapshot(),
        "pole/redis" => RedisSnapshot(),
        _ => SeaweedFSSnapshot(),
    };

    private async Task AssertBlockedWithoutPlacementAsync(ManifestFile[] files, string resourceType)
    {
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files)).Status);
        Assert.False(await DbContext.ResourceDeployments.Find(item => item.ResourceType == resourceType).AnyAsync());
    }

    private async Task<ResolvedResourcePlacement> PlacementAsync(string resourceType) =>
        (await DbContext.ResourceDeployments.Find(item => item.ResourceType == resourceType).SingleAsync())
        .ResolvedPlacement;
}
