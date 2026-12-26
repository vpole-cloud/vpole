// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

[Collection(IntegrationTestCollection.Global3)]
public sealed class StorageProfileGitOpsContractsTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture, IntegrationSchemaProfile.StorageCatalog)
{
    [Theory]
    [InlineData("")]
    [InlineData("Uppercase")]
    [InlineData("1disk")]
    [InlineData("invalid_name")]
    public void FactoryRejectsInvalidTechnicalNames(string name)
    {
        var profile = Candidate();
        Assert.Throws<ArgumentException>(() => StorageProfileFactory.Create(
            name,
            profile.DisplayName,
            profile.Description,
            profile.MediaType,
            profile.PerformanceTier,
            profile.IsEnabled,
            profile.IsDefault,
            profile.TargetMappings,
            [ResourceTypeId.Create("third-party/widget")],
            profile.TenantAccess,
            profile.SizeLimits,
            StorageProfileFactory.DefaultOptions));
    }

    [Fact]
    public async Task ConcurrentCreateUsesGlobalNameIndexAndRollsBackLoserOutbox()
    {
        await new StorageProfileMigration().Up(Fixture.Database);
        var first = Candidate() with { TechnicalName = "shared-storage" };
        var second = Candidate() with { TechnicalName = first.TechnicalName };
        var create = Services.GetRequiredService<PersistCreatedStorageProfile>();
        var results = await Task.WhenAll(create(first, TestAuditActors.User), create(second, TestAuditActors.User));
        Assert.Single(results, result => result.Value is StorageProfile);
        Assert.Single(results, result => result.Value is StorageProfileTechnicalNameConflict);
        Assert.Equal(
            1,
            await DbContext.CountAllOutboxMessagesAsync("pole.storage-profiles/v1/storage-profile-catalog-changed"));
    }

    [Fact]
    public async Task NoOpUpdateDoesNotAppendOutboxAndTechnicalNameIsPermanent()
    {
        var profile = Candidate();
        var create = Services.GetRequiredService<PersistCreatedStorageProfile>();
        Assert.IsType<StorageProfile>((await create(profile, TestAuditActors.User)).Value);
        var update = Services.GetRequiredService<PersistUpdatedStorageProfile>();
        Assert.IsType<StorageProfile>((await update(profile, profile, TestAuditActors.User)).Value);
        Assert.Equal(
            1,
            await DbContext.CountAllOutboxMessagesAsync("pole.storage-profiles/v1/storage-profile-catalog-changed"));
        await Assert.ThrowsAsync<ArgumentException>(() => update(
            profile,
            profile with { TechnicalName = "renamed", Revision = 2 },
            TestAuditActors.User));
    }

    [Fact]
    public async Task CreationFenceRepeatsThePolicyCheckWithCurrentValues()
    {
        var profile = await CreateAsync();
        var edited = profile with
        {
            Revision = 2,
            Description = "Edited after the read",
            SizeLimits = StorageProfileSizeLimits.Create(1, 20),
        };
        await Services.GetRequiredService<PersistUpdatedStorageProfile>()(profile, edited, TestAuditActors.User);
        var fence = Services.GetRequiredService<FenceStorageProfileResolution>();
        var input = new StorageProfileResolutionFenceRequest(
            new StorageProfileResolutionRequest(
                profile.Id,
                TestData.DefaultDeploymentTargetId,
                Data.TenantId,
                ResourceTypeId.Create("third-party/widget"),
                SizeGb: 10),
            "standard");
        using var session = await Fixture.Database.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<StorageProfileResolutionFenced>((await fence(input, session)).Value);
        Assert.IsType<StorageProfileResolutionFenceRejected>(
            (await fence(input with { Selection = input.Selection with { SizeGb = 21 } }, session)).Value);
        Assert.IsType<StorageProfileResolutionFenceRejected>(
            (await fence(input with { StorageClassName = "fast" }, session)).Value);
        await session.CommitTransactionAsync();
    }

    [Fact]
    public async Task SizeCheckUsesOnlyTheCurrentLimits()
    {
        var profile = await CreateAsync();
        await DbContext.StorageProfiles.ReplaceOneAsync(
            item => item.Id == profile.Id,
            profile with { IsEnabled = false, SizeLimits = StorageProfileSizeLimits.Create(5, 20) });
        var check = Services.GetRequiredService<CheckStorageProfileSize>();

        Assert.IsType<StorageProfileSizeAllowed>((await check(profile.Id, 20)).Value);
        Assert.IsType<StorageProfileSizeNotAllowed>(
            Assert.IsType<StorageProfileResolutionError>((await check(profile.Id, 21)).Value).Value);
        Assert.IsType<StorageProfileSizeNotAllowed>(
            Assert.IsType<StorageProfileResolutionError>((await check(profile.Id, 4)).Value).Value);
        Assert.IsType<StorageProfileNotFound>(
            Assert.IsType<StorageProfileResolutionError>((await check(ObjectId.GenerateNewId().ToString(), 10)).Value)
                .Value);
    }

    [Fact]
    public async Task NameLookupReturnsTheIdentityEvenWhenTheProfileIsDisabled()
    {
        var profile = await CreateAsync();
        await DbContext.StorageProfiles.ReplaceOneAsync(
            item => item.Id == profile.Id,
            profile with { IsEnabled = false });
        var find = Services.GetRequiredService<FindStorageProfileId>();

        Assert.Equal(profile.Id, await find(profile.TechnicalName));
        Assert.Null(await find("unknown-storage"));
    }

    private async Task<StorageProfile> CreateAsync()
    {
        var profile = Candidate();
        return Assert.IsType<StorageProfile>(
            (await Services.GetRequiredService<PersistCreatedStorageProfile>()(profile, TestAuditActors.User)).Value);
    }

    private static StorageProfile Candidate() => TestData.SeedStorageProfile(
        ObjectId.GenerateNewId().ToString(),
        isDefault: false);
}
