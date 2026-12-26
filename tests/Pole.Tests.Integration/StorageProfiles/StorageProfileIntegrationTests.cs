// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Application;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.StorageProfiles.Application.Endpoints;
using Pole.Features.StorageProfiles.Application.Endpoints.KubernetesInventory;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

[Collection(IntegrationTestCollection.Global3)]
public sealed class StorageProfileIntegrationTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture, IntegrationSchemaProfile.StorageCatalog)
{
    private const string SecondDeploymentTargetId = "507f1f77bcf86cd799439097";
    private static readonly ResourceTypeId Widget = ResourceTypeId.Create("third-party/widget");

    [Fact]
    public async Task GetStorageProfiles_ReturnsProfiles_DefaultFirstThenDisplayName()
    {
        await DbContext.StorageProfiles.DeleteManyAsync(Builders<StorageProfile>.Filter.Empty);
        var archiveId = ObjectId.GenerateNewId().ToString();
        var defaultId = ObjectId.GenerateNewId().ToString();
        var bulkId = ObjectId.GenerateNewId().ToString();
        await DbContext.StorageProfiles.InsertManyAsync(
        [
            CreateProfile(
                archiveId,
                "Archive HDD",
                "bulk",
                [ResourceTypeId.Create("pole/postgresql")],
                isEnabled: false),
            CreateProfile(
                defaultId,
                "Default SSD",
                "standard",
                [ResourceTypeId.Create("third-party/widget")],
                isDefault: true),
            CreateProfile(bulkId, "Bulk SSD", "fast", [ResourceTypeId.Create("third-party/widget")]),
        ]);

        var responseOutcome = await Mediator.Send(new GetStorageProfilesRequest());
        var response
            = Assert.IsAssignableFrom<IReadOnlyCollection<StorageProfileDto>>(responseOutcome.AssertSuccess().Value);

        Assert.Equal([defaultId, archiveId, bulkId], response.Select(profile => profile.Id).ToArray());
        Assert.All(response, profile => Assert.Equal(1, profile.Revision));
        Assert.Contains(
            response,
            profile => profile.Id == archiveId && !profile.IsEnabled &&
                Assert.Single(profile.TargetMappings).DeploymentTargetId == TestData.DefaultDeploymentTargetId);
    }

    [Fact]
    public async Task Create_ReturnsTypedError_ForUnknownTargetStorageClass()
    {
        var result = await Mediator.Send(
            new CreateStorageProfileRequest(
                ValidCreateBody(
                    targetMappings:
                    [
                        new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "missing-class"),
                    ]),
                TestAuditActors.CurrentUser));

        var invalid = Assert.IsType<StorageProfileTargetMappingsInvalid>(result.AssertSuccess().Value);
        Assert.Contains("Body.TargetMappings[0].StorageClassName", invalid.Errors.Keys);
    }

    [Fact]
    public async Task Create_ReturnsDiscoveryUnavailableWithoutPersistingProfile()
    {
        var result = await Mediator.Send(
            new CreateStorageProfileRequest(
                ValidCreateBody(
                    displayName: "Unavailable target",
                    targetMappings:
                    [
                        new StorageProfileTargetMappingRequestBody(SecondDeploymentTargetId, "standard"),
                    ]),
                TestAuditActors.CurrentUser));

        var error = Assert.IsType<KubernetesStorageDiscoveryUnavailable>(result.AssertSuccess().Value);
        Assert.Equal(SecondDeploymentTargetId, error.DeploymentTargetId);
        Assert.False(
            await DbContext.StorageProfiles.Find(profile => profile.DisplayName == "Unavailable target").AnyAsync());
    }

    [Fact]
    public async Task Create_RequestValidationRejectsDuplicateTargetsAndBlankSelectedTenantIds()
    {
        var duplicateResult = await Mediator.Send(
            new CreateStorageProfileRequest(
                ValidCreateBody(
                    targetMappings:
                    [
                        new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "standard"),
                        new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "fast"),
                    ]),
                TestAuditActors.CurrentUser));
        var duplicateValidation = duplicateResult.AssertValidationRejected();
        Assert.Contains("Body.TargetMappings", duplicateValidation.Errors.Keys);

        var tenantResult = await Mediator.Send(
            new CreateStorageProfileRequest(
                ValidCreateBody(tenantAccess: new StorageProfileTenantAccessDto("SelectedTenants", ["   "])),
                TestAuditActors.CurrentUser));
        var tenantValidation = tenantResult.AssertValidationRejected();
        Assert.Contains("Body.TenantAccess.TenantIds[0]", tenantValidation.Errors.Keys);
    }

    [Fact]
    public async Task Create_PersistsTargetMappingsAndInitialRevision()
    {
        var responseOutcome = await Mediator.Send(
            new CreateStorageProfileRequest(ValidCreateBody(), TestAuditActors.CurrentUser));
        var response = Assert.IsType<StorageProfileDto>(responseOutcome.AssertSuccess().Value);

        Assert.Equal(1, response.Revision);
        var mapping = Assert.Single(response.TargetMappings);
        Assert.Equal(TestData.DefaultDeploymentTargetId, mapping.DeploymentTargetId);
        Assert.Equal("fast", mapping.StorageClassName);
        var persisted = await DbContext.StorageProfiles.Find(profile => profile.Id == response.Id).SingleAsync();
        Assert.Equal(1, persisted.Revision);
        Assert.Equal(
            StorageProfileTargetMapping.Create(TestData.DefaultDeploymentTargetId, "fast"),
            Assert.Single(persisted.TargetMappings));
    }

    [Fact]
    public async Task Update_IsRevisionFenced_AndRevisionizesPreviousDefaultDemotion()
    {
        await DbContext.StorageProfiles.DeleteManyAsync(Builders<StorageProfile>.Filter.Empty);
        var previousDefaultId = ObjectId.GenerateNewId().ToString();
        var targetId = ObjectId.GenerateNewId().ToString();
        await DbContext.StorageProfiles.InsertManyAsync(
        [
            CreateProfile(
                previousDefaultId,
                "Previous Default",
                "standard",
                [ResourceTypeId.Create("third-party/widget")],
                isDefault: true),
            CreateProfile(targetId, "Fast Widget", "fast", [ResourceTypeId.Create("third-party/widget")]),
        ]);

        var responseOutcome = await Mediator.Send(
            new UpdateStorageProfileRequest(
                targetId,
                ValidUpdateBody(
                    revision: 1,
                    displayName: "Fast Widget Updated",
                    isDefault: true,
                    allowedResourceTypes: ["third-party/widget"],
                    sizeLimits: new StorageProfileSizeLimitsDto(2, 50)),
                TestAuditActors.CurrentUser));
        var response = Assert.IsType<StorageProfileDto>(responseOutcome.AssertSuccess().Value);

        Assert.Equal(targetId, response.Id);
        Assert.Equal("Fast Widget Updated", response.DisplayName);
        Assert.True(response.IsDefault);
        Assert.Equal(2, response.Revision);
        Assert.Equal(new StorageProfileSizeLimitsDto(2, 50), response.SizeLimits);

        var previousDefault = await DbContext.StorageProfiles
            .Find(profile => profile.Id == previousDefaultId)
            .SingleAsync();
        Assert.False(previousDefault.IsDefault);
        Assert.Equal(2, previousDefault.Revision);

        var stale = await Mediator.Send(
            new UpdateStorageProfileRequest(
                targetId,
                ValidUpdateBody(revision: 1, displayName: "Stale update"),
                TestAuditActors.CurrentUser));
        Assert.IsType<StorageProfileRevisionConflict>(stale.AssertSuccess().Value);
    }

    [Fact]
    public async Task Update_NoOpPreservesRevision()
    {
        var outboxBefore = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        var existing = await DbContext.StorageProfiles
            .Find(profile => profile.Id == TestData.DefaultStorageProfileId)
            .SingleAsync();

        var responseOutcome = await Mediator.Send(
            new UpdateStorageProfileRequest(
                existing.Id,
                new UpdateStorageProfileRequestBody(
                    existing.DisplayName,
                    existing.Description,
                    existing.IsEnabled,
                    existing.IsDefault,
                    existing.TargetMappings
                        .Select(mapping => new StorageProfileTargetMappingRequestBody(
                            mapping.DeploymentTargetId,
                            mapping.StorageClassName))
                        .ToArray(),
                    existing.AllowedResourceTypes.Select(type => type.ToString()).ToArray(),
                    new StorageProfileTenantAccessDto(
                        existing.TenantAccess.Mode.ToString(),
                        existing.TenantAccess.TenantIds.ToArray()),
                    new StorageProfileSizeLimitsDto(existing.SizeLimits!.MinSizeGb, existing.SizeLimits.MaxSizeGb),
                    existing.Revision),
                TestAuditActors.CurrentUser));
        var response = Assert.IsType<StorageProfileDto>(responseOutcome.AssertSuccess().Value);

        Assert.Equal(existing.Revision, response.Revision);
        var persisted = await DbContext.StorageProfiles.Find(profile => profile.Id == existing.Id).SingleAsync();
        Assert.Equal(existing.UpdatedAtUtc, persisted.UpdatedAtUtc);
        Assert.Equal(outboxBefore, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Update_RejectsAChangedMappingWithoutWriting()
    {
        var existing = await DbContext.StorageProfiles
            .Find(profile => profile.Id == TestData.DefaultStorageProfileId)
            .SingleAsync();

        var result = await Mediator.Send(
            new UpdateStorageProfileRequest(
                existing.Id,
                ValidUpdateBody(existing.Revision, isDefault: true),
                TestAuditActors.CurrentUser));

        var invalid = Assert.IsType<StorageProfileTargetMappingsInvalid>(result.AssertSuccess().Value);
        Assert.Contains(TestData.DefaultDeploymentTargetId, Assert.Single(invalid.Errors["Body.TargetMappings"]));
        var saved = await DbContext.StorageProfiles.Find(profile => profile.Id == existing.Id).SingleAsync();
        Assert.Equal(existing.TargetMappings, saved.TargetMappings);
        Assert.Equal(existing.Revision, saved.Revision);
    }

    [Fact]
    public async Task Update_ChecksOnlyAddedMappingsAgainstTheirTargets()
    {
        var profile = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Unavailable target",
            "class-that-is-gone",
            [ResourceTypeId.Create("third-party/widget")]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        StorageProfileTargetMappingRequestBody[] kept =
            [new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "class-that-is-gone")];

        var renamed = await Mediator.Send(
            new UpdateStorageProfileRequest(
                profile.Id,
                ValidUpdateBody(revision: 1, displayName: "Renamed", targetMappings: kept),
                TestAuditActors.CurrentUser));
        var added = await Mediator.Send(
            new UpdateStorageProfileRequest(
                profile.Id,
                ValidUpdateBody(
                    revision: 2,
                    targetMappings:
                    [
                        .. kept,
                        new StorageProfileTargetMappingRequestBody(SecondDeploymentTargetId, "standard"),
                    ]),
                TestAuditActors.CurrentUser));

        Assert.Equal("Renamed", Assert.IsType<StorageProfileDto>(renamed.AssertSuccess().Value).DisplayName);
        Assert.Equal(
            SecondDeploymentTargetId,
            Assert.IsType<KubernetesStorageDiscoveryUnavailable>(added.AssertSuccess().Value).DeploymentTargetId);
    }

    [Fact]
    public async Task Update_RemovesAMappingOnlyWhenNoPlacementUsesTheProfileOnThatTarget()
    {
        var profile = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Two targets",
            "fast",
            [ResourceTypeId.Create("third-party/widget")],
            additionalMappings: [StorageProfileTargetMapping.Create(SecondDeploymentTargetId, "second-fast")]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        await Deployments.InsertOneAsync(Placement(profile.Id, SecondDeploymentTargetId));
        var update = Services.GetRequiredService<PersistUpdatedStorageProfile>();

        var used = await update(
            profile,
            WithMappings(profile, profile.TargetMappings.Single(IsDefaultTarget)),
            TestAuditActors.User);

        var referenced = Assert.IsType<StorageProfileTargetsReferenced>(used.Value);
        Assert.Equal(profile.Id, referenced.StorageProfileId);
        Assert.Equal([SecondDeploymentTargetId], referenced.DeploymentTargetIds);

        var unused = await update(
            profile,
            WithMappings(profile, profile.TargetMappings.Single(mapping => !IsDefaultTarget(mapping))),
            TestAuditActors.User);

        Assert.Equal(
            SecondDeploymentTargetId,
            Assert.Single(Assert.IsType<StorageProfile>(unused.Value).TargetMappings).DeploymentTargetId);
    }

    [Fact]
    public async Task Update_RemovingAMappingRacesANewPlacementWithoutStrandingIt()
    {
        var profile = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Raced",
            "fast",
            [ResourceTypeId.Create("third-party/widget")],
            additionalMappings: [StorageProfileTargetMapping.Create(SecondDeploymentTargetId, "second-fast")]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        var update = Services.GetRequiredService<PersistUpdatedStorageProfile>();
        var fence = Services.GetRequiredService<FenceStorageProfileResolution>();
        var admitted = new StorageProfileResolutionFenceRequest(
            new StorageProfileResolutionRequest(
                profile.Id,
                SecondDeploymentTargetId,
                Data.TenantId,
                ResourceTypeId.Create("third-party/widget"),
                SizeGb: 5),
            "second-fast");

        // The placement transaction is open while the removal starts, and commits first.
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<StorageProfileResolutionFenced>((await fence(admitted, session)).Value);
            await Deployments.InsertOneAsync(session, Placement(profile.Id, SecondDeploymentTargetId));
            var removal = Task.Run(() => update(
                profile,
                WithMappings(profile, profile.TargetMappings.Single(IsDefaultTarget)),
                TestAuditActors.User));
            await Task.WhenAny(removal, Task.Delay(TimeSpan.FromMilliseconds(200)));
            await session.CommitTransactionAsync();
            Assert.True((await removal).Value is StorageProfileTargetsReferenced or StorageProfileRevisionConflict);
        }

        var fenced = await DbContext.StorageProfiles.Find(item => item.Id == profile.Id).SingleAsync();
        Assert.Equal(2, fenced.TargetMappings.Count);

        // The removal commits first, so the placement that was admitted before it is rejected.
        await Deployments.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty);
        Assert.IsType<StorageProfile>(
            (await update(
                fenced,
                WithMappings(fenced, fenced.TargetMappings.Single(IsDefaultTarget)),
                TestAuditActors.User)).Value);
        using var late = await Fixture.Client.StartSessionAsync();
        late.StartTransaction();
        Assert.IsType<StorageProfileResolutionFenceRejected>((await fence(admitted, late)).Value);
        await late.AbortTransactionAsync();
    }

    [Fact]
    public async Task Delete_RemovesOnlyAProfileThatIsNeitherDefaultNorUsed()
    {
        var profile = CreateProfile(ObjectId.GenerateNewId().ToString(), "Retired", "fast", [Widget]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        var defaultProfile = await DbContext.StorageProfiles.Find(item => item.IsDefault).SingleAsync();
        await Deployments.InsertOneAsync(Placement(profile.Id, TestData.DefaultDeploymentTargetId));
        var delete = Services.GetRequiredService<DeleteStorageProfile>();

        var rejectedDefault = await delete(defaultProfile.Id, defaultProfile.Revision, TestAuditActors.User);
        var used = await delete(profile.Id, profile.Revision, TestAuditActors.User);
        var kept = await DbContext.StorageProfiles
            .Find(item => item.Id == profile.Id || item.Id == defaultProfile.Id)
            .CountDocumentsAsync();
        await Deployments.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty);
        var unused = await delete(profile.Id, profile.Revision, TestAuditActors.User);

        Assert.IsType<DefaultStorageProfileCannotBeDeleted>(rejectedDefault.Value);
        Assert.Equal(
            profile.Id,
            Assert.IsType<StorageProfileReferencedByResourceDeployment>(used.Value).StorageProfileId);
        Assert.Equal(2, kept);
        Assert.IsType<StorageProfileDeleted>(unused.Value);
        Assert.False(await DbContext.StorageProfiles.Find(item => item.Id == profile.Id).AnyAsync());
    }

    [Fact]
    public async Task Delete_RacesANewPlacementWithoutStrandingIt()
    {
        var profile = CreateProfile(ObjectId.GenerateNewId().ToString(), "Raced", "fast", [Widget]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        var delete = Services.GetRequiredService<DeleteStorageProfile>();
        var fence = Services.GetRequiredService<FenceStorageProfileResolution>();
        var admitted = new StorageProfileResolutionFenceRequest(
            new StorageProfileResolutionRequest(
                profile.Id,
                TestData.DefaultDeploymentTargetId,
                Data.TenantId,
                Widget,
                SizeGb: 5),
            "fast");

        // The placement transaction is open while the deletion starts, and commits first.
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<StorageProfileResolutionFenced>((await fence(admitted, session)).Value);
            await Deployments.InsertOneAsync(session, Placement(profile.Id, TestData.DefaultDeploymentTargetId));
            var deletion = Task.Run(() => delete(profile.Id, profile.Revision, TestAuditActors.User));
            await Task.WhenAny(deletion, Task.Delay(TimeSpan.FromMilliseconds(200)));
            await session.CommitTransactionAsync();
            Assert.IsType<StorageProfileReferencedByResourceDeployment>((await deletion).Value);
        }

        Assert.True(await DbContext.StorageProfiles.Find(item => item.Id == profile.Id).AnyAsync());

        // The deletion commits first, so the placement that was admitted before it is rejected.
        await Deployments.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty);
        Assert.IsType<StorageProfileDeleted>((await delete(profile.Id, profile.Revision, TestAuditActors.User)).Value);
        using var late = await Fixture.Client.StartSessionAsync();
        late.StartTransaction();
        Assert.IsType<StorageProfileResolutionFenceRejected>((await fence(admitted, late)).Value);
        await late.AbortTransactionAsync();
    }

    [Fact]
    public async Task Update_DoesNotOverwriteAResolutionFenceWrittenAfterItsSnapshot()
    {
        var profile = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Fenced profile",
            "fast",
            [ResourceTypeId.Create("third-party/widget")]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        var fence = Services.GetRequiredService<FenceStorageProfileResolution>();
        using (var session = await Fixture.Client.StartSessionAsync())
        {
            session.StartTransaction();
            var fenced = await fence(
                new StorageProfileResolutionFenceRequest(
                    new StorageProfileResolutionRequest(
                        profile.Id,
                        TestData.DefaultDeploymentTargetId,
                        Data.TenantId,
                        ResourceTypeId.Create("third-party/widget"),
                        SizeGb: 5),
                    "fast"),
                session);
            Assert.IsType<StorageProfileResolutionFenced>(fenced.Value);
            await session.CommitTransactionAsync();
        }

        var replacement = profile.Reconfigure(
            "Fenced profile updated",
            profile.Description,
            profile.IsEnabled,
            profile.IsDefault,
            profile.TargetMappings,
            profile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            profile.TenantAccess,
            profile.SizeLimits,
            profile.UpdatedAtUtc.AddSeconds(1));
        var update = Services.GetRequiredService<PersistUpdatedStorageProfile>();

        var result = await update(profile, replacement, TestAuditActors.User);

        Assert.IsType<StorageProfileRevisionConflict>(result.Value);
        var saved = await DbContext.StorageProfiles.Find(item => item.Id == profile.Id).SingleAsync();
        Assert.Equal(profile.Revision, saved.Revision);
        Assert.Equal(1, saved.ResolutionFence);
        Assert.Equal(profile.DisplayName, saved.DisplayName);
    }

    [Fact]
    public async Task GetAvailable_UsesOnlyTheMappingOfTheCluster()
    {
        await DbContext.StorageProfiles.DeleteManyAsync(Builders<StorageProfile>.Filter.Empty);
        var bothTargetsId = ObjectId.GenerateNewId().ToString();
        var defaultOnlyId = ObjectId.GenerateNewId().ToString();
        await DbContext.StorageProfiles.InsertManyAsync(
        [
            CreateProfile(
                bothTargetsId,
                "Both targets",
                "standard",
                [ResourceTypeId.Create("third-party/widget")],
                additionalMappings:
                [
                    StorageProfileTargetMapping.Create(SecondDeploymentTargetId, "second-fast"),
                ]),
            CreateProfile(defaultOnlyId, "Default only", "fast", [ResourceTypeId.Create("third-party/widget")]),
        ]);
        var discovery = new TestStorageDiscoveryService(
            new Dictionary<string, IReadOnlyCollection<string>>
            {
                [TestData.DefaultDeploymentTargetId] = ["standard", "fast"],
                [SecondDeploymentTargetId] = ["second-fast"],
            });
        var services = new ServiceCollection();
        services.AddSingleton<IMongoDatabase>(Fixture.Database);
        services.AddSingleton(discovery);
        services.AddSingleton<DiscoverKubernetesStorageClassNames>(discovery.GetStorageClassNamesAsync);
        services.AddStorageProfilesFeature();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var cluster = TestData.SeedDeploymentTarget() with { Id = SecondDeploymentTargetId };
        ResolveOnlyDeploymentTarget resolveTarget = (_, _) =>
            Task.FromResult<DeploymentTargetLookupDto?>(cluster.ToLookupDto());
        var handler = new GetAvailableStorageProfilesHandler(
            resolveTarget,
            scope.ServiceProvider.GetRequiredService<DiscoverKubernetesStorageClassNames>(),
            scope.ServiceProvider.GetRequiredService<LoadAvailableStorageProfiles>());

        var responseOutcome = await handler.HandleAsync(
            new GetAvailableStorageProfilesRequest("third-party/widget", Data.TenantId));
        var response = Assert.IsAssignableFrom<IReadOnlyCollection<AvailableStorageProfileDto>>(responseOutcome.Value);

        Assert.Equal([bothTargetsId], response.Select(profile => profile.Id).ToArray());
        Assert.Equal([SecondDeploymentTargetId], discovery.RequestedDeploymentTargetIds);
        var offered = response.Single().ToJson();
        Assert.DoesNotContain("second-fast", offered, StringComparison.Ordinal);
        Assert.DoesNotContain(SecondDeploymentTargetId, offered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InventoryEndpoints_RouteEveryQueryToTheRequestedTarget()
    {
        var discovery = Services.GetRequiredService<TestStorageDiscoveryService>();

        var classesOutcome = await Mediator.Send(
            new GetKubernetesStorageClassesRequest(TestData.DefaultDeploymentTargetId));
        var classes = Assert.IsAssignableFrom<IReadOnlyCollection<KubernetesStorageClassDto>>(
            classesOutcome.AssertSuccess().Value);
        var volumesOutcome = await Mediator.Send(
            new GetKubernetesPersistentVolumesRequest(TestData.DefaultDeploymentTargetId));
        var volumes = Assert.IsAssignableFrom<IReadOnlyCollection<KubernetesPersistentVolumeDto>>(
            volumesOutcome.AssertSuccess().Value);
        var claimsOutcome = await Mediator.Send(
            new GetKubernetesPersistentVolumeClaimsRequest(TestData.DefaultDeploymentTargetId));
        var claims = Assert.IsAssignableFrom<IReadOnlyCollection<KubernetesPersistentVolumeClaimDto>>(
            claimsOutcome.AssertSuccess().Value);

        Assert.Equal(["bulk", "fast", "standard"], classes.Select(item => item.Name).ToArray());
        Assert.Equal("pv-standard-1", Assert.Single(volumes).Name);
        Assert.Equal(Data.TenantId, Assert.Single(claims).Owner.TenantId);
        Assert.Equal(Enumerable.Repeat(TestData.DefaultDeploymentTargetId, 3), discovery.RequestedDeploymentTargetIds);
    }

    [Fact]
    public async Task InventoryRequestValidation_RejectsInvalidTargetId()
    {
        var result = await Mediator.Send(new GetKubernetesStorageClassesRequest("not-an-object-id"));

        var validation = result.AssertValidationRejected();
        Assert.Contains("DeploymentTargetId", validation.Errors.Keys);
    }

    [Fact]
    public async Task Resolve_ReturnsExactTargetMapping()
    {
        await DbContext.StorageProfiles.DeleteManyAsync(Builders<StorageProfile>.Filter.Empty);
        var profile = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Multi-target Widget",
            "standard",
            [ResourceTypeId.Create("third-party/widget")],
            additionalMappings:
            [
                StorageProfileTargetMapping.Create(SecondDeploymentTargetId, "second-fast"),
            ]);
        await DbContext.StorageProfiles.InsertOneAsync(profile);
        var discovery = new TestStorageDiscoveryService(
            new Dictionary<string, IReadOnlyCollection<string>>
            {
                [TestData.DefaultDeploymentTargetId] = ["standard"],
                [SecondDeploymentTargetId] = ["second-fast"],
            });
        var services = new ServiceCollection();
        services.AddSingleton<IMongoDatabase>(Fixture.Database);
        services.AddSingleton(discovery);
        services.AddSingleton<DiscoverKubernetesStorageClassNames>(discovery.GetStorageClassNamesAsync);
        services.AddStorageProfilesFeature();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var resolve = scope.ServiceProvider.GetRequiredService<ResolveStorageProfile>();

        var resolvedOutcome = await resolve(
            new StorageProfileResolutionRequest(
                profile.Id,
                SecondDeploymentTargetId,
                Data.TenantId,
                ResourceTypeId.Create("third-party/widget"),
                SizeGb: 5));
        var resolved = Assert.IsType<ResolvedStorageProfile>(resolvedOutcome.Value);

        Assert.Equal(profile.Id, resolved.ProfileId);
        Assert.Equal(SecondDeploymentTargetId, resolved.DeploymentTargetId);
        Assert.Equal("second-fast", resolved.StorageClassName);
        Assert.Equal([SecondDeploymentTargetId], discovery.RequestedDeploymentTargetIds);
    }

    [Fact]
    public async Task Resolve_RejectsMissingTargetMappingWithoutQueryingAnotherTarget()
    {
        var resolve = Services.GetRequiredService<ResolveStorageProfile>();
        var discovery = Services.GetRequiredService<TestStorageDiscoveryService>();

        var result = await resolve(
            new StorageProfileResolutionRequest(
                TestData.DefaultStorageProfileId,
                SecondDeploymentTargetId,
                Data.TenantId,
                ResourceTypeId.Create("third-party/widget"),
                SizeGb: 5));

        Assert.IsType<StorageProfileDeploymentTargetNotConfigured>(
            Assert.IsType<StorageProfileResolutionError>(result.Value).Value);
        Assert.Empty(discovery.RequestedDeploymentTargetIds);
    }

    [Fact]
    public async Task Resolve_ReturnsTypedError_ForCrossTenantProfile()
    {
        await DbContext.StorageProfiles.DeleteManyAsync(Builders<StorageProfile>.Filter.Empty);
        var profileId = ObjectId.GenerateNewId().ToString();
        await DbContext.StorageProfiles.InsertOneAsync(
            CreateProfile(
                profileId,
                "Other Tenant Redis",
                "standard",
                [ResourceTypeId.Create("third-party/widget")],
                tenantAccess: StorageProfileTenantAccess.Create(
                    StorageProfileTenantAccessMode.SelectedTenants,
                    ["507f1f77bcf86cd799439205"])));
        var resolve = Services.GetRequiredService<ResolveStorageProfile>();

        var result = await resolve(
            new StorageProfileResolutionRequest(
                profileId,
                TestData.DefaultDeploymentTargetId,
                Data.TenantId,
                ResourceTypeId.Create("third-party/widget"),
                SizeGb: 5));

        Assert.IsType<StorageProfileTenantAccessDenied>(
            Assert.IsType<StorageProfileResolutionError>(result.Value).Value);
    }

    [Fact]
    public async Task Choose_GivesEveryNameThatTheTenantCannotUseTheSameAnswer()
    {
        var open = CreateProfile(ObjectId.GenerateNewId().ToString(), "Open", "standard", [Widget]);
        var disabled = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Disabled",
            "standard",
            [Widget],
            isEnabled: false);
        var closed = CreateProfile(
            ObjectId.GenerateNewId().ToString(),
            "Closed",
            "standard",
            [Widget],
            tenantAccess: StorageProfileTenantAccess.Create(
                StorageProfileTenantAccessMode.SelectedTenants,
                ["507f1f77bcf86cd799439205"]));
        await DbContext.StorageProfiles.InsertManyAsync([open, disabled, closed]);
        var choose = Services.GetRequiredService<ChooseStorageProfile>();

        foreach (var name in new[] { "Not a name", "", "unknown", disabled.TechnicalName, closed.TechnicalName })
            Assert.Equal(
                new NamedStorageProfileUnavailable(name),
                (await choose(Request(new NamedStorageProfile(name)))).Value);

        foreach (var choice in new StorageProfileChoice[]
                 {
                     new NamedStorageProfile(open.TechnicalName), new AcceptedStorageProfile(open.Id),
                 })
            Assert.Equal(
                open.Id,
                Assert.IsType<ResolvedStorageProfile>((await choose(Request(choice))).Value).ProfileId);

        Assert.IsType<StorageProfileTenantAccessDenied>(
            Assert.IsType<StorageProfileResolutionError>(
                    (await choose(Request(new AcceptedStorageProfile(closed.Id)))).Value)
                .Value);
        Assert.IsType<StorageProfileSizeNotAllowed>(
            Assert.IsType<StorageProfileResolutionError>(
                    (await choose(Request(new NamedStorageProfile(open.TechnicalName), sizeGb: 101))).Value)
                .Value);

        ChooseStorageProfileRequest Request(StorageProfileChoice choice, int sizeGb = 5) => new(
            choice,
            TestData.DefaultDeploymentTargetId,
            Data.TenantId,
            Widget,
            sizeGb);
    }

    [Fact]
    public async Task Resolve_ThrowsForStructuralContractInput()
    {
        var resolve = Services.GetRequiredService<ResolveStorageProfile>();

        await Assert.ThrowsAsync<ArgumentException>(() => resolve(
            new StorageProfileResolutionRequest(
                "not-an-object-id",
                TestData.DefaultDeploymentTargetId,
                Data.TenantId,
                ResourceTypeId.Create("third-party/widget"),
                SizeGb: 5)));
    }

    [Fact]
    public async Task Migration_CreatesTargetAvailabilityAndSingleDefaultIndexes()
    {
        await new StorageProfileMigration().Up(Fixture.Database);
        var indexes = await Fixture.Database
            .GetCollection<BsonDocument>("StorageProfiles")
            .Indexes
            .List()
            .ToListAsync();

        Assert.Contains(indexes, index => index["name"] == "UX_StorageProfiles_Default");
        Assert.Contains(indexes, index => index["name"] == "IX_StorageProfiles_Target_Availability");

        await Assert.ThrowsAsync<MongoWriteException>(() => DbContext.StorageProfiles.InsertOneAsync(
            CreateProfile(
                ObjectId.GenerateNewId().ToString(),
                "Second default",
                "fast",
                [ResourceTypeId.Create("third-party/widget")],
                isDefault: true)));
    }

    private IMongoCollection<BsonDocument> Deployments =>
        Fixture.Database.GetCollection<BsonDocument>("ResourceDeployments");

    private static BsonDocument Placement(string storageProfileId, string targetId) => new()
    {
        ["ResolvedPlacement"] = new BsonDocument
        {
            ["DeploymentTargetId"] = ObjectId.Parse(targetId),
            ["Storage"] = new BsonDocument { ["StorageProfileId"] = ObjectId.Parse(storageProfileId) },
        },
    };

    private static bool IsDefaultTarget(StorageProfileTargetMapping mapping) =>
        mapping.DeploymentTargetId == TestData.DefaultDeploymentTargetId;

    private static StorageProfile WithMappings(StorageProfile profile, params StorageProfileTargetMapping[] mappings) =>
        profile.Reconfigure(
            profile.DisplayName,
            profile.Description,
            profile.IsEnabled,
            profile.IsDefault,
            mappings,
            profile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            profile.TenantAccess,
            profile.SizeLimits,
            profile.UpdatedAtUtc.AddSeconds(1));

    private static CreateStorageProfileRequestBody ValidCreateBody(
        string displayName = "Fast SSD",
        IReadOnlyCollection<StorageProfileTargetMappingRequestBody>? targetMappings = null,
        IReadOnlyCollection<string>? allowedResourceTypes = null,
        StorageProfileTenantAccessDto? tenantAccess = null,
        StorageProfileSizeLimitsDto? sizeLimits = null,
        bool isDefault = false) => new(
        TechnicalName: "storage-" + ObjectId.GenerateNewId(),
        DisplayName: displayName,
        Description: "Fast tenant storage",
        MediaType: "SSD",
        PerformanceTier: "Fast",
        IsEnabled: true,
        IsDefault: isDefault,
        TargetMappings: targetMappings ??
        [
            new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "fast"),
        ],
        AllowedResourceTypes: allowedResourceTypes ?? ["third-party/widget", "pole/postgresql"],
        TenantAccess: tenantAccess ?? new StorageProfileTenantAccessDto("AllTenants", []),
        SizeLimits: sizeLimits ?? new StorageProfileSizeLimitsDto(1, 100));

    private static UpdateStorageProfileRequestBody ValidUpdateBody(
        long revision,
        string displayName = "Fast SSD",
        IReadOnlyCollection<StorageProfileTargetMappingRequestBody>? targetMappings = null,
        IReadOnlyCollection<string>? allowedResourceTypes = null,
        StorageProfileTenantAccessDto? tenantAccess = null,
        StorageProfileSizeLimitsDto? sizeLimits = null,
        bool isDefault = false) => new(
        DisplayName: displayName,
        Description: "Fast tenant storage",
        IsEnabled: true,
        IsDefault: isDefault,
        TargetMappings: targetMappings ??
        [
            new StorageProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, "fast"),
        ],
        AllowedResourceTypes: allowedResourceTypes ?? ["third-party/widget", "pole/postgresql"],
        TenantAccess: tenantAccess ?? new StorageProfileTenantAccessDto("AllTenants", []),
        SizeLimits: sizeLimits ?? new StorageProfileSizeLimitsDto(1, 100),
        Revision: revision);

    private static StorageProfile CreateProfile(
        string id,
        string displayName,
        string storageClassName,
        IEnumerable<ResourceTypeId> allowedResourceTypes,
        StorageProfileTenantAccess? tenantAccess = null,
        bool isEnabled = true,
        bool isDefault = false,
        IEnumerable<StorageProfileTargetMapping>? additionalMappings = null)
    {
        var mappings = new[]
        {
            StorageProfileTargetMapping.Create(TestData.DefaultDeploymentTargetId, storageClassName),
        }.Concat(additionalMappings ?? []);
        return StorageProfileFactory.Create(
            technicalName: "storage-" + ObjectId.GenerateNewId(),
            displayName,
            description: displayName,
            StorageMediaType.SSD,
            StoragePerformanceTier.Standard,
            isEnabled,
            isDefault,
            mappings,
            allowedResourceTypes,
            tenantAccess ?? StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
            StorageProfileSizeLimits.Create(1, 100),
            StorageProfileFactory.DefaultOptions with
            {
                Id = id,
            });
    }
}
