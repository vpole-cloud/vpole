// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Outbox.Domain;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.ResultType;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

public sealed class RedisIntegrationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string OtherTenantId = "507f1f77bcf86cd799439010";

    [Fact]
    public void FeatureRegistration_ResolvesRedisCapabilities()
    {
        var catalog = Services.GetRequiredService<QuotaCatalog>();
        Assert.True(catalog.Contains(CpuQuota.QuotaKey));
        Assert.True(catalog.Contains(RedisServiceCountQuota.QuotaKey));
        Assert.DoesNotContain(catalog.Definitions, quota => quota.Key.Value == "WebServiceCount");
        Assert.IsType<RedisQuotaProfile>(catalog.GetProfile<RedisQuotaInput>());
        _ = Services.GetRequiredService<LoadRedisById>();
        _ = Services.GetRequiredService<LoadRedisPage>();
        _ = Services.GetRequiredService<PersistCreatedRedis>();
        _ = Services.GetRequiredService<PersistUpdatedRedis>();
        _ = Services.GetRequiredService<BeginRedisDeletion>();
        _ = Services.GetRequiredService<FinalizeRedisDeletion>();
        _ = Services.GetRequiredService<RedisResourceDeploymentAdapter>();
        _ = Services.GetRequiredService<ResolveStorageProfile>();
        _ = Services.GetRequiredService<AdmitDeploymentTargetForNewWorkload>();
    }

    [Fact]
    public async Task LoadById_RejectsMalformedStructuralIdentity()
    {
        var loadRedisById = Services.GetRequiredService<LoadRedisById>();

        await Assert.ThrowsAsync<ArgumentException>(() => loadRedisById(
            "not-a-tenant-id",
            ObjectId.GenerateNewId().ToString(),
            CancellationToken.None));
    }

    [Fact]
    public async Task PersistUpdate_RejectsADeletingReplacement()
    {
        var current = await DbContext.InsertRedisAsync(SeedRedis(RedisTestData.TenantId, "invalid-update-transition"));
        var replacement = current.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(7));
        var persistUpdatedRedis = Services.GetRequiredService<PersistUpdatedRedis>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DbContext.RunOutcomeInTransactionAsync<Unit>(async (transaction, cancellationToken) =>
            {
                await persistUpdatedRedis(
                    new RedisUpdate(current, replacement),
                    transaction.Session,
                    cancellationToken);
                return transaction.Commit(Unit.Value);
            }));
    }

    [Fact]
    public async Task PersistUpdate_RejectsRename()
    {
        var current = await DbContext.InsertRedisAsync(SeedRedis(RedisTestData.TenantId, "immutable-name"));
        var replacement = current with { Name = "renamed" };
        var persistUpdatedRedis = Services.GetRequiredService<PersistUpdatedRedis>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DbContext.RunOutcomeInTransactionAsync<Unit>(async (transaction, cancellationToken) =>
            {
                await persistUpdatedRedis(
                    new RedisUpdate(current, replacement),
                    transaction.Session,
                    cancellationToken);
                return transaction.Commit(Unit.Value);
            }));
    }

    [Fact]
    public async Task Create_Succeeds_WithValidRequest()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());

        var result = await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name));

        var response = result.AssertSuccess();

        var savedRedis
            = await DbContext.RedisServices.Find(redis => redis.Id == response.RedisId).FirstOrDefaultAsync();
        Assert.NotNull(savedRedis);
        var deployment = await DbContext.ResourceDeployments
            .Find(candidate => candidate.ResourceId == response.RedisId)
            .SingleAsync();
        var defaultProfile = await DbContext.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .Find(profile => profile.IsDefault)
            .SingleAsync();
        Assert.Equal(defaultProfile.Id, deployment.ResolvedPlacement.Compute.ComputeProfileId);
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-created"));
        var outbox = await DbContext.OutboxMessages
            .Find(message => message.EventType == "pole.redis/v1/redis-service-created")
            .SingleAsync();
        Assert.Equal(RedisTestData.TenantId, outbox.TenantId);
        var registration = await DbContext.ResourceRegistrations
            .Find(item => item.ResourceId == savedRedis.Id)
            .SingleAsync();
        Assert.Equal(RedisResourceDeployment.ResourceType.Value, registration.ResourceTypeId);
        Assert.Equal(resourceGroup.Id, registration.ResourceGroupId);
    }

    [Fact]
    public async Task Create_RejectsDuplicateNameWithinTenant()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var request = RedisTestData.CreateRedis(resourceGroup.Name, "orders-cache");

        _ = (await Mediator.Send(request)).AssertSuccess();
        var duplicate = await Mediator.Send(request);

        Assert.Equal("orders-cache", duplicate.AssertRefused<RedisServiceNameAlreadyExists>().Name);
    }

    [Fact]
    public async Task PersistCreate_DoesNotReportIdCollisionAsNameCollision()
    {
        var existing = await DbContext.InsertRedisAsync(SeedRedis(RedisTestData.TenantId, "existing-id"));
        var collidingId = SeedRedis(RedisTestData.TenantId, "different-name") with
        {
            Id = existing.Id,
        };
        var persistCreatedRedis = Services.GetRequiredService<PersistCreatedRedis>();

        var exception = await Assert.ThrowsAsync<MongoWriteException>(() =>
            DbContext.RunOutcomeInTransactionAsync<Unit>(async (transaction, cancellationToken) =>
            {
                await persistCreatedRedis(transaction.Session, collidingId, cancellationToken);
                return transaction.Commit(Unit.Value);
            }));

        Assert.Equal(ServerErrorCategory.DuplicateKey, exception.WriteError.Category);
    }

    [Fact]
    public async Task NameIndexAllowsSameNameInAnotherTenantAndAnotherKind()
    {
        var first = SeedRedis(RedisTestData.TenantId, "shared-name");
        var otherTenant = SeedRedis(OtherTenantId, "shared-name");
        await DbContext.RedisServices.InsertOneAsync(first);
        await DbContext.RedisServices.InsertOneAsync(otherTenant);

        var otherKind = DbContext.Database.GetCollection<BsonDocument>("Postgres");
        await otherKind.InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId(),
                ["TenantId"] = RedisTestData.TenantId,
                ["Name"] = "shared-name",
            });

        Assert.Equal(2L, await DbContext.RedisServices.CountDocumentsAsync(item => item.Name == "shared-name"));
        Assert.Equal(1L, await otherKind.CountDocumentsAsync(new BsonDocument("Name", "shared-name")));
    }

    [Fact]
    public async Task Create_ReturnsValidationFailure_ForInvalidName()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var request = RedisTestData.CreateRedis(resourceGroup.Name, "Bad Name");

        var result = await Mediator.Send(request);

        var validation = result.AssertValidationRejected();
        Assert.Contains("Name", validation.Errors.Keys);
    }

    [Fact]
    public async Task Create_ReturnsValidationFailure_ForIncompleteStorage()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var command = RedisTestData.CreateRedis(resourceGroup.Name);

        var invalid = await Mediator.Send(command with { Storage = new RedisStorageSpec(0, "") });
        var missing = await Mediator.Send(command with { Storage = null!, Tags = null! });

        Assert.Equal(["Storage.Profile", "Storage.SizeGb"], invalid.AssertValidationRejected().Errors.Keys.Order());
        Assert.Equal(["Storage", "Tags"], missing.AssertValidationRejected().Errors.Keys.Order());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("Not a name")]
    [InlineData("")]
    public async Task Create_NamesTheReferenceThatDoesNotExist(string name)
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var command = RedisTestData.CreateRedis(resourceGroup.Name);
        foreach (var (reference, refused) in new[]
                 {
                     (RedisReference.IsolationScope,
                         command with { Placement = new RedisPlacementSpec(IsolationScope: name) }),
                     (RedisReference.ComputeProfile,
                         command with { Placement = new RedisPlacementSpec(ComputeProfile: name) }),
                     (RedisReference.StorageProfile,
                         command with { Storage = new RedisStorageSpec(5, name.Length == 0 ? "-" : name) }),
                 })
            Assert.Equal(
                new RedisReferenceUnavailable(
                    reference,
                    reference == RedisReference.StorageProfile && name.Length == 0 ? "-" : name),
                (await Mediator.Send(refused)).AssertRefused<RedisReferenceUnavailable>());

        Assert.Equal(0L, await DbContext.RedisServices.CountDocumentsAsync(FilterDefinition<Redis>.Empty));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_AnswersForAnotherTenantsProfileAsForAMissingOne(bool enabled)
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var otherTenant = ObjectId.GenerateNewId().ToString();
        await DbContext.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(
                RedisTestData.SeedComputeProfile(ObjectId.GenerateNewId().ToString(), isDefault: false) with
                {
                    TechnicalName = "private-compute",
                    TenantAccess = SelectedTenantsComputeProfileAccess.Create([otherTenant]),
                    IsEnabled = enabled,
                });
        await DbContext.StorageProfiles.InsertOneAsync(
            RedisTestData.SeedStorageProfile(id: ObjectId.GenerateNewId().ToString(), isDefault: false) with
            {
                TechnicalName = "private-storage",
                TenantAccess = StorageProfileTenantAccess.Create(
                    StorageProfileTenantAccessMode.SelectedTenants,
                    [otherTenant]),
                IsEnabled = enabled,
            });
        var command = RedisTestData.CreateRedis(resourceGroup.Name);

        // The other profile is valid, unknown or hidden too; that must not change the answer for the first one.
        foreach (var storage in new[] { command.Storage.Profile, "missing", "private-storage" })
        foreach (var compute in new[] { "missing", "private-compute" })
            Assert.Equal(
                new RedisReferenceUnavailable(RedisReference.ComputeProfile, compute),
                (await Mediator.Send(
                    command with
                    {
                        Placement = new RedisPlacementSpec(ComputeProfile: compute),
                        Storage = new RedisStorageSpec(5, storage),
                    })).AssertRefused<RedisReferenceUnavailable>());
        foreach (var storage in new[] { "missing", "private-storage" })
            Assert.Equal(
                new RedisReferenceUnavailable(RedisReference.StorageProfile, storage),
                (await Mediator.Send(command with { Storage = new RedisStorageSpec(5, storage) }))
                .AssertRefused<RedisReferenceUnavailable>());

        // A visible compute profile that the target lacks is refused before any storage profile is looked at.
        await DbContext.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(
                RedisTestData.SeedComputeProfile(ObjectId.GenerateNewId().ToString(), isDefault: false) with
                {
                    TechnicalName = "elsewhere",
                    TargetMappings = [],
                });
        foreach (var storage in new[] { "missing", "private-storage" })
            Assert.Equal(
                ComputeProfileUnavailableReason.DeploymentTargetNotConfigured,
                Assert.IsType<ComputeProfileUnavailable>(
                        (await Mediator.Send(
                            command with
                            {
                                Placement = new RedisPlacementSpec(ComputeProfile: "elsewhere"),
                                Storage = new RedisStorageSpec(5, storage),
                            })).AssertRefused<ComputeProfileResolutionError>()
                        .Value)
                    .Reason);
    }

    /// <summary>A new service is prepared and activated in one transaction, as a declaration is in two.</summary>
    [Fact]
    public async Task Create_LeavesAnActiveServiceThatWasPreparedFirst()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());

        var created = (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();

        var redis = await DbContext.RedisServices.Find(item => item.Id == created.RedisId).SingleAsync();
        Assert.IsType<ActiveRedisLifecycle>(redis.Lifecycle);
        Assert.Equal(2, redis.Revision);
        Assert.Equal(redis.Revision, (await LoadDeploymentAsync(redis.Id)).ResourceRevision);
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-created"));
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-updated"));
    }

    [Fact]
    public async Task PersistCreate_AbortsRedisAndOutbox_WhenTransactionFails()
    {
        var redis = SeedRedis(RedisTestData.TenantId, "aborted-create");
        var persistCreatedRedis = Services.GetRequiredService<PersistCreatedRedis>();

        var result = await DbContext.RunOutcomeInTransactionAsync<TransactionAborted>(async (
            transaction, cancellationToken) =>
        {
            await persistCreatedRedis(transaction.Session, redis, cancellationToken);
            return transaction.Abort(new TransactionAborted("Abort the containing workflow."));
        });

        Assert.Equal("Abort the containing workflow.", result.Message);
        Assert.Equal(0L, await DbContext.RedisServices.CountDocumentsAsync(candidate => candidate.Id == redis.Id));
        Assert.Equal(0L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-created"));
    }

    [Fact]
    public async Task Update_ChangesTagsWithoutResizingStorage()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var createResult = await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name));
        var created = createResult.AssertSuccess();

        (await Mediator.Send(RedisTestData.ConfigureRedis(tags: ["cache", "prod"]))).AssertSuccess();

        var updated = await DbContext.RedisServices.Find(redis => redis.Id == created.RedisId).FirstOrDefaultAsync();
        Assert.NotNull(updated);
        Assert.Equal(5, updated.Spec.Storage.SizeGb);
        Assert.Equal(RedisTestData.DefaultStorageProfileId, updated.Spec.Storage.StorageProfileId);
        Assert.Equal(["cache", "prod"], updated.Tags.Order());
        // The creation published the first one when it activated the service.
        var outbox = await DbContext.OutboxMessages
            .Find(message => message.EventType == "pole.redis/v1/redis-service-updated")
            .ToListAsync();
        Assert.Equal(2, outbox.Count);
        Assert.All(outbox, message => Assert.Equal(RedisTestData.TenantId, message.TenantId));
    }

    [Fact]
    public async Task Update_WithoutComputeProfile_PreservesExistingSnapshot()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var createResult = await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name));
        var created = createResult.AssertSuccess();
        var originalDeployment = await LoadDeploymentAsync(created.RedisId);
        await RenameDefaultComputeProfileAsync("Renamed compute");

        (await Mediator.Send(RedisTestData.ConfigureRedis(tags: "updated"))).AssertSuccess();
        var updatedDeployment = await LoadDeploymentAsync(created.RedisId);
        Assert.Equal(
            originalDeployment.ResolvedPlacement.Compute.ToBsonDocument(),
            updatedDeployment.ResolvedPlacement.Compute.ToBsonDocument());
    }

    [Fact]
    public async Task Update_WithCurrentComputeProfile_KeepsPlacementValues()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var createResult = await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name));
        var created = createResult.AssertSuccess();
        var originalDeployment = await LoadDeploymentAsync(created.RedisId);
        var updatedProfile = await RenameDefaultComputeProfileAsync("Renamed compute");

        (await Mediator.Send(
                RedisTestData.ConfigureRedis(tags: "updated") with { ComputeProfile = updatedProfile.TechnicalName }))
            .AssertSuccess();
        var updatedDeployment = await LoadDeploymentAsync(created.RedisId);
        Assert.Equal(
            originalDeployment.ResolvedPlacement.Compute.ToBsonDocument(),
            updatedDeployment.ResolvedPlacement.Compute.ToBsonDocument());
    }

    [Fact]
    public async Task DisabledProfile_BlocksANewSelectionButNotAnUpdateOfAServiceThatUsesIt()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var profile = RedisTestData.SeedComputeProfile(
            ObjectId.GenerateNewId().ToString(),
            requestedCpuMillis: 400,
            requestedMemoryMi: 450,
            isDefault: false);
        var profiles = DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        await profiles.InsertOneAsync(profile);
        var defaultRequest = RedisTestData.CreateRedis(resourceGroup.Name);
        var createRequest = defaultRequest with
        {
            Placement = new RedisPlacementSpec(ComputeProfile: profile.TechnicalName),
        };
        var created = (await Mediator.Send(createRequest)).AssertSuccess();
        var originalDeployment = await LoadDeploymentAsync(created.RedisId);

        var disabled = profile.Reconfigure(
            profile.DisplayName,
            profile.Description,
            profile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            profile.TenantAccess,
            profile.TargetMappings,
            isEnabled: false,
            isDefault: false,
            profile.UpdatedAtUtc.AddMinutes(1));
        await profiles.ReplaceOneAsync(candidate => candidate.Id == profile.Id, disabled);

        (await Mediator.Send(RedisTestData.ConfigureRedis(tags: "updated"))).AssertSuccess();
        var preservedDeployment = await LoadDeploymentAsync(created.RedisId);
        Assert.Equal(
            originalDeployment.ResolvedPlacement.Compute.ToBsonDocument(),
            preservedDeployment.ResolvedPlacement.Compute.ToBsonDocument());

        (await Mediator.Send(
                RedisTestData.ConfigureRedis(tags: "updated") with { ComputeProfile = profile.TechnicalName }))
            .AssertSuccess();
        Assert.Equal(
            originalDeployment.ResolvedPlacement.Compute.ToBsonDocument(),
            (await LoadDeploymentAsync(created.RedisId)).ResolvedPlacement.Compute.ToBsonDocument());

        (await Mediator.Send(defaultRequest with { Name = "other-redis" })).AssertSuccess();
        var rejected = await Mediator.Send(
            RedisTestData.ConfigureRedis("other-redis", "updated") with { ComputeProfile = profile.TechnicalName });
        Assert.Equal(
            new RedisReferenceUnavailable(RedisReference.ComputeProfile, profile.TechnicalName),
            rejected.AssertRefused<RedisReferenceUnavailable>());
    }

    [Fact]
    public async Task Update_KeepsStorage_AndRefusesAnotherOne()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();
        var other = RedisTestData.SeedStorageProfile(
            ObjectId.GenerateNewId().ToString(),
            storageClassName: "fast",
            isDefault: false);
        await DbContext.StorageProfiles.InsertOneAsync(other);

        (await SendAsync(5, RedisTestData.DefaultStorageProfileName)).AssertSuccess();
        (await SendAsync(6, RedisTestData.DefaultStorageProfileName)).AssertRefused<RedisStorageResizeUnsupported>();
        // An existing, an unknown and a malformed name get one answer.
        foreach (var profile in new[] { other.TechnicalName, "unknown", "Not a name" })
            (await SendAsync(5, profile)).AssertRefused<RedisStorageProfileChangeNotAllowed>();

        Task<MediatorResult<RedisCommandOutcome>> SendAsync(int sizeGb, string profile) => Mediator.Send(
            RedisTestData.ConfigureRedis() with { Storage = new RedisStorageSpec(sizeGb, profile) });
    }

    [Fact]
    public async Task Update_ChangesOnlyAnExpectedVersion()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();
        var events = await DbContext.OutboxMessages.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty);

        foreach (var stale in new ImmutableHashSet<ResourceVersion>[] { [new(created.RedisId, 1)], [] })
            (await Mediator.Send(RedisTestData.ConfigureRedis(tags: "stale") with { ExpectedVersions = stale }))
                .AssertRefused<RedisRevisionChanged>();
        Assert.Equal(events, await DbContext.OutboxMessages.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty));

        (await Mediator.Send(
            RedisTestData.ConfigureRedis(tags: "current") with
            {
                ExpectedVersions = [new(created.RedisId, 1), new(created.RedisId, 2)],
            })).AssertSuccess();
        var stored = await DbContext.RedisServices.Find(redis => redis.Id == created.RedisId).SingleAsync();
        Assert.Equal(["current"], stored.Tags);
        Assert.Equal(3, stored.Revision);
    }

    /// <summary>Every new service gets the same first revisions, so only the ID tells it from its predecessor.</summary>
    [Fact]
    public async Task Update_OfARecreatedService_RefusesTheVersionOfItsPredecessor()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();
        var predecessor = await DbContext.RedisServices.Find(redis => redis.Id == created.RedisId).SingleAsync();
        await DbContext.RedisServices.DeleteOneAsync(redis => redis.Id == predecessor.Id);
        await DbContext.RedisServices.InsertOneAsync(predecessor with { Id = ObjectId.GenerateNewId().ToString() });

        var result = await Mediator.Send(
            RedisTestData.ConfigureRedis(tags: "stale") with
            {
                ExpectedVersions = [new(predecessor.Id, predecessor.Revision)],
            });

        result.AssertRefused<RedisRevisionChanged>();
        Assert.Empty((await DbContext.RedisServices.Find(FilterDefinition<Redis>.Empty).SingleAsync()).Tags);
    }

    [Fact]
    public async Task Update_IsRefused_WhileTheServiceIsBeingDeleted()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();
        (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();

        (await Mediator.Send(RedisTestData.ConfigureRedis(tags: "late"))).AssertRefused<RedisUpdateUnavailable>();

        Assert.Empty((await DbContext.RedisServices.Find(redis => redis.Id == created.RedisId).SingleAsync()).Tags);
    }

    [Fact]
    public async Task GetList_AppliesPagination()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());

        await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name, "redis-alpha"));
        await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name, "redis-beta"));

        var result = await Mediator.Send(
            new GetRedisServicesRequest
            {
                TenantId = RedisTestData.TenantId,
                PageNumber = 2,
                PageSize = 1,
            });

        var response = result.AssertSuccess();
        Assert.Single(response.Items);
        Assert.Equal(2L, response.TotalCount);
        Assert.Equal(2, response.PageNumber);
        Assert.Equal(1, response.PageSize);
    }

    [Fact]
    public async Task GetById_ReturnsNotFound_ForAnotherTenantsRedis()
    {
        var foreignRedis = await DbContext.InsertRedisAsync(SeedRedis(OtherTenantId, "foreign-detail"));

        var result = await Mediator.Send(new GetRedisServiceByIdRequest(foreignRedis.Id, RedisTestData.TenantId));

        var notFound = result.AssertSuccess<GetRedisServiceByIdOutcome>().AssertFailure();
        Assert.Equal(foreignRedis.Id, notFound.RedisId);
    }

    [Fact]
    public async Task GetList_ReturnsOnlySelectedTenantsRedis()
    {
        var ownRedis = await DbContext.InsertRedisAsync(SeedRedis(RedisTestData.TenantId, "own-list"));
        await DbContext.InsertRedisAsync(SeedRedis(OtherTenantId, "foreign-list"));

        var result = await Mediator.Send(
            new GetRedisServicesRequest
            {
                TenantId = RedisTestData.TenantId,
                PageNumber = 1,
                PageSize = 10,
            });

        var response = result.AssertSuccess();
        var item = Assert.Single(response.Items);
        Assert.Equal(ownRedis.Id, item.Id);
        Assert.Equal(1L, response.TotalCount);
    }

    [Fact]
    public async Task Update_ReturnsNotFound_ForAnotherTenantsRedis()
    {
        var foreignRedis = await DbContext.InsertRedisAsync(SeedRedis(OtherTenantId, "foreign-update"));

        var result = await Mediator.Send(RedisTestData.ConfigureRedis(foreignRedis.Name, "updated"));

        Assert.IsType<TenantResourceNotFound>(Assert.IsType<PipelineRejected>(result.Value).Reason);
        var stored = await DbContext.RedisServices.Find(redis => redis.Id == foreignRedis.Id).SingleAsync();
        Assert.Equal(foreignRedis.Revision, stored.Revision);
        Assert.Equal(0L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-updated"));
    }

    [Fact]
    public async Task PersistUpdate_ReturnsConflict_ForStaleRevision()
    {
        var current = await DbContext.InsertRedisAsync(SeedRedis(RedisTestData.TenantId, "stale-update"));
        var concurrent = current.ActivatePrepared(ImmutableHashSet.Create("concurrent"));
        await DbContext.RedisServices.ReplaceOneAsync(redis => redis.Id == current.Id, concurrent);
        var intended = current.ActivatePrepared(ImmutableHashSet.Create("intended"));
        var persistUpdatedRedis = Services.GetRequiredService<PersistUpdatedRedis>();

        var result = await DbContext.RunOutcomeInTransactionAsync<PersistUpdatedRedisOutcome>(async (
            transaction, cancellationToken) =>
        {
            var outcome = await persistUpdatedRedis(
                new RedisUpdate(current, intended),
                transaction.Session,
                cancellationToken);
            return outcome switch
            {
                RedisUpdated success => transaction.Commit(success),
                RedisUpdateConflict error => transaction.Abort(error),
                RedisGitOwnedConfiguration error => transaction.Abort(error),
            };
        });

        Assert.Equal(current.Id, Assert.IsType<RedisUpdateConflict>(result.Value).RedisId);
        var stored = await DbContext.RedisServices.Find(redis => redis.Id == current.Id).SingleAsync();
        Assert.Equal(ImmutableHashSet.Create("concurrent"), stored.Tags);
        Assert.Equal(0L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-updated"));
    }

    [Fact]
    public async Task BeginDeletion_ReturnsConflict_ForStaleRevision()
    {
        var current = await DbContext.InsertRedisAsync(SeedRedis(RedisTestData.TenantId, "stale-delete"));
        var concurrent = current.ActivatePrepared(ImmutableHashSet.Create("concurrent"));
        await DbContext.RedisServices.ReplaceOneAsync(redis => redis.Id == current.Id, concurrent);
        var deleting = current.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(7));
        var beginRedisDeletion = Services.GetRequiredService<BeginRedisDeletion>();

        var result = await DbContext.RunOutcomeInTransactionAsync<BeginRedisDeletionOutcome>(async (
            transaction, cancellationToken) =>
        {
            var outcome = await beginRedisDeletion(
                new RedisDeletion(current, deleting),
                transaction.Session,
                cancellationToken);
            return outcome switch
            {
                RedisDeletionStarted success => transaction.Commit(success),
                RedisSecretBindingRemovalRequired error => transaction.Abort(error),
                RedisDeletionConflict error => transaction.Abort(error),
                RedisGitOwnedConfiguration error => transaction.Abort(error),
            };
        });

        Assert.Equal(current.Id, Assert.IsType<RedisDeletionConflict>(result.Value).RedisId);
        var stored = await DbContext.RedisServices.Find(redis => redis.Id == current.Id).SingleAsync();
        Assert.IsType<ActiveRedisLifecycle>(stored.Lifecycle);
        Assert.Equal(ImmutableHashSet.Create("concurrent"), stored.Tags);
    }

    [Fact]
    public async Task Delete_marks_the_service_and_does_not_remove_its_deployment()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var createResult = await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name));
        var created = createResult.AssertSuccess();

        const string updated = "pole.redis/v1/redis-service-updated";
        var before = await DbContext.CountOutboxMessagesAsync(updated);

        var deleteResult = await Mediator.Send(RedisTestData.DeleteRedis());

        var response = deleteResult.AssertSuccess();
        Assert.Equal(created.RedisId, response.RedisId);

        var deleting = await DbContext.RedisServices.Find(redis => redis.Id == created.RedisId).SingleAsync();
        Assert.IsType<DeletingRedisLifecycle>(deleting.Lifecycle);
        Assert.Equal(
            0L,
            await DbContext.CountOutboxMessagesAsync(
                "pole.resource-deployments/v1/resource-deployment-deletion-requested"));
        Assert.Equal(0L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-deleted"));
        // Open pages and the search hear of it even while the placement waits for its namespace.
        Assert.Equal(before + 1, await DbContext.CountOutboxMessagesAsync(updated));
    }

    [Fact]
    public async Task Delete_ReturnsNotFound_WhenRedisDoesNotExist() =>
        AssertNotFound(await Mediator.Send(RedisTestData.DeleteRedis("absent")));

    [Fact]
    public async Task Delete_ReturnsNotFound_ForAnotherTenantsRedis()
    {
        var foreignRedis = await DbContext.InsertRedisAsync(SeedRedis(OtherTenantId, "foreign-delete"));

        AssertNotFound(await Mediator.Send(RedisTestData.DeleteRedis("foreign-delete")));

        var stored = await DbContext.RedisServices.Find(redis => redis.Id == foreignRedis.Id).SingleAsync();
        Assert.IsType<ActiveRedisLifecycle>(stored.Lifecycle);
        Assert.Equal(
            0L,
            await DbContext.CountOutboxMessagesAsync(
                "pole.resource-deployments/v1/resource-deployment-deletion-requested"));
    }

    [Fact]
    public async Task Delete_RemovesOnlyAnExpectedVersion()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();

        foreach (var stale in new ImmutableHashSet<ResourceVersion>[]
                 {
                     [new(created.RedisId, 1)], [new(ObjectId.GenerateNewId().ToString(), 2)], [],
                 })
            (await Mediator.Send(RedisTestData.DeleteRedis() with { ExpectedVersions = stale }))
                .AssertRefused<RedisRevisionChanged>();
        Assert.IsType<ActiveRedisLifecycle>(
            (await DbContext.RedisServices.Find(redis => redis.Id == created.RedisId).SingleAsync()).Lifecycle);

        (await Mediator.Send(RedisTestData.DeleteRedis() with { ExpectedVersions = [new(created.RedisId, 2)] }))
            .AssertSuccess();
    }

    /// <summary>The repeated command answers with the running deletion and changes nothing, also its events.</summary>
    [Fact]
    public async Task Delete_ThatIsRepeated_ChangesNothing()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        (await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name))).AssertSuccess();
        var first = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        var stored = await DbContext.RedisServices.Find(FilterDefinition<Redis>.Empty).SingleAsync();
        var events = await DbContext.OutboxMessages.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty);

        var repeated = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();

        Assert.Equal(first.RedisId, repeated.RedisId);
        Assert.Equal(first.Placement.DeploymentRevision, repeated.Placement.DeploymentRevision);
        Assert.Equal(
            stored.ToBsonDocument(),
            (await DbContext.RedisServices.Find(FilterDefinition<Redis>.Empty).SingleAsync()).ToBsonDocument());
        Assert.Equal(events, await DbContext.OutboxMessages.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty));
    }

    [Fact]
    public async Task FinalizeDeletion_IsTenantScoped_AtomicAndIdempotent()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var createResult = await Mediator.Send(RedisTestData.CreateRedis(resourceGroup.Name, "finalize-redis"));
        var created = createResult.AssertSuccess();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis("finalize-redis"))).AssertSuccess();
        _ = (await Mediator.Send(new EraseRedis(RedisTestData.TenantId, "finalize-redis"))).AssertSuccess();
        await ActivatorUtilities.CreateInstance<RedisRetentionJob>(Services).ProcessAsync(CancellationToken.None);

        var deployment = await DbContext.ResourceDeployments
            .Find(candidate => candidate.TenantId == RedisTestData.TenantId &&
                candidate.ResourceType == RedisResourceDeployment.ResourceType.Value &&
                candidate.ResourceId == created.RedisId)
            .SingleAsync();
        var startedAtUtc = deployment.UpdatedAtUtc.AddSeconds(1);
        var claimId = ObjectId.GenerateNewId().ToString();
        var reconciling = deployment.Start(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Delete,
            claimId,
            startedAtUtc,
            startedAtUtc.AddMinutes(1));
        var deletedDeployment = reconciling.Complete(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Delete,
            claimId,
            [],
            startedAtUtc.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            candidate => candidate.Id == deployment.Id,
            deletedDeployment);
        var finalizeRedisDeletion = Services.GetRequiredService<FinalizeRedisDeletion>();

        var wrongTenantResult = await finalizeRedisDeletion(OtherTenantId, created.RedisId, CancellationToken.None);

        Assert.IsType<RedisDeletionFinalized>(wrongTenantResult.Value);
        Assert.Equal(1L, await DbContext.RedisServices.CountDocumentsAsync(redis => redis.Id == created.RedisId));
        Assert.Equal(0L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-deleted"));

        var result = await finalizeRedisDeletion(RedisTestData.TenantId, created.RedisId, CancellationToken.None);
        var repeatedResult = await finalizeRedisDeletion(
            RedisTestData.TenantId,
            created.RedisId,
            CancellationToken.None);

        Assert.IsType<RedisDeletionFinalized>(result.Value);
        Assert.IsType<RedisDeletionFinalized>(repeatedResult.Value);
        Assert.Equal(0L, await DbContext.RedisServices.CountDocumentsAsync(redis => redis.Id == created.RedisId));
        Assert.Equal(
            0L,
            await DbContext.ResourceDeployments.CountDocumentsAsync(candidate =>
                candidate.TenantId == RedisTestData.TenantId &&
                candidate.ResourceType == RedisResourceDeployment.ResourceType.Value &&
                candidate.ResourceId == created.RedisId));
        Assert.Equal(
            0L,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(registration =>
                registration.ResourceId == created.RedisId));
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.redis/v1/redis-service-deleted"));
        var outbox = await DbContext.OutboxMessages
            .Find(message => message.EventType == "pole.redis/v1/redis-service-deleted")
            .SingleAsync();
        Assert.Equal(RedisTestData.TenantId, outbox.TenantId);
    }

    private static void AssertNotFound(MediatorResult<RedisCommandOutcome> result) =>
        Assert.IsType<TenantResourceNotFound>(Assert.IsType<PipelineRejected>(result.Value).Reason);

    private static Redis SeedRedis(string tenantId, string name) => RedisFactory.Create(
        tenantId,
        name,
        ObjectId.GenerateNewId().ToString(),
        RedisTestData.ValidRedisSpec(),
        RedisFactory.DefaultCreateOptions);

    private Task<ResourceDeployment> LoadDeploymentAsync(string redisId) => DbContext.ResourceDeployments
        .Find(candidate => candidate.TenantId == RedisTestData.TenantId &&
            candidate.ResourceType == RedisResourceDeployment.ResourceType.Value && candidate.ResourceId == redisId)
        .SingleAsync();

    private async Task<ComputeProfile> RenameDefaultComputeProfileAsync(string displayName)
    {
        var profiles = DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var current = await profiles.Find(profile => profile.IsDefault).SingleAsync();
        var replacement = current.Reconfigure(
            displayName,
            current.Description,
            current.AllowedResourceTypes.Select(ResourceTypeId.Create),
            current.TenantAccess,
            current.TargetMappings,
            current.IsEnabled,
            current.IsDefault,
            current.UpdatedAtUtc.AddMinutes(1));
        await profiles.ReplaceOneAsync(profile => profile.Id == current.Id, replacement);
        return replacement;
    }

    private sealed record TransactionAborted(
        string Message
    );
}
