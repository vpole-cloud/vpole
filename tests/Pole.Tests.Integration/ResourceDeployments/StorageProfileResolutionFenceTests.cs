// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

[Collection(IntegrationTestCollection.Global2)]
public sealed class StorageProfileResolutionFenceTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string ProfileId = "507f1f77bcf86cd799439051";
    private const string TargetId = "507f1f77bcf86cd799439052";

    public override Task InitializeAsync() => base.InitializeAsync();

    public override Task DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task Fence_WritesAgainstTheSelectedProfileAndTargetMapping()
    {
        var profile = StorageProfileFactory.Create(
            technicalName: "storage-" + ObjectId.GenerateNewId(),
            "fast",
            "Fast storage",
            StorageMediaType.SSD,
            StoragePerformanceTier.Fast,
            isEnabled: true,
            isDefault: false,
            [StorageProfileTargetMapping.Create(TargetId, "fast")],
            [ResourceTypeId.Create("third-party/widget")],
            StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
            StorageProfileSizeLimits.Create(1, 100),
            new StorageProfileFactory.CreateOptions(ProfileId, DateTime.UtcNow));
        await Fixture.DbContext.StorageProfiles.InsertOneAsync(profile);
        var result = await FenceAsync(Request("fast"));

        Assert.IsType<StorageProfileResolutionFenced>(result.Value);
        var saved = await Fixture.DbContext.StorageProfiles.Find(item => item.Id == ProfileId).SingleAsync();
        Assert.Equal(1, saved.ResolutionFence);
        Assert.Equal(profile.Revision, saved.Revision);
    }

    [Fact]
    public async Task Fence_RejectsAnotherStorageClassThanTheProfileMaps()
    {
        var profile = StorageProfileFactory.Create(
            technicalName: "storage-" + ObjectId.GenerateNewId(),
            "fast",
            "Fast storage",
            StorageMediaType.SSD,
            StoragePerformanceTier.Fast,
            isEnabled: true,
            isDefault: false,
            [StorageProfileTargetMapping.Create(TargetId, "fast")],
            [ResourceTypeId.Create("third-party/widget")],
            StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
            StorageProfileSizeLimits.Create(1, 100),
            new StorageProfileFactory.CreateOptions(ProfileId, DateTime.UtcNow));
        await Fixture.DbContext.StorageProfiles.InsertOneAsync(profile);
        var result = await FenceAsync(Request("replaced-since-the-read"));

        Assert.IsType<StorageProfileResolutionFenceRejected>(result.Value);
    }

    [Fact]
    public async Task Fence_ThrowsForStructuralResolutionInput()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => FenceAsync(
            Request("fast") with
            {
                Selection = Request("fast").Selection with { DeploymentTargetId = "not-an-object-id" }
            }));
    }

    private static StorageProfileResolutionFenceRequest Request(string storageClassName) => new(
        new StorageProfileResolutionRequest(
            ProfileId,
            TargetId,
            "507f1f77bcf86cd799439053",
            ResourceTypeId.Create("third-party/widget"),
            SizeGb: 10),
        storageClassName);

    private async Task<FenceStorageProfileResolutionOutcome> FenceAsync(StorageProfileResolutionFenceRequest request)
    {
        using var provider = TestServiceProviderFactory.Create(Fixture);
        using var scope = provider.CreateScope();
        var fence = scope.ServiceProvider.GetRequiredService<FenceStorageProfileResolution>();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        try
        {
            var result = await fence(request, session);
            if (result is StorageProfileResolutionFenced)
                await session.CommitTransactionAsync();
            else
                await session.AbortTransactionAsync();
            return result;
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }
    }
}
