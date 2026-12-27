// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Features.Audit.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Application.Credentials;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Unit = Pole.ResultType.Unit;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

public sealed class PostgresIntegrationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private IMongoCollection<Secret> Credentials => DbContext.Database.GetCollection<Secret>("Secrets");

    private IMongoCollection<SecretVersion> Versions =>
        DbContext.Database.GetCollection<SecretVersion>("SecretVersions");

    private static FilterDefinition<Secret> ForCluster(string id) =>
        Builders<Secret>.Filter.Eq("Management.ResourceId", id);

    [Fact]
    public void FeatureRegistration_ResolvesPostgresCapabilities()
    {
        var catalog = Services.GetRequiredService<QuotaCatalog>();
        Assert.True(catalog.Contains(PostgresClusterCountQuota.QuotaKey));
        Assert.IsType<PostgresQuotaProfile>(catalog.GetProfile<PostgresQuotaInput>());
        _ = Services.GetRequiredService<LoadPostgresClusterById>();
        _ = Services.GetRequiredService<LoadPostgresClusterPage>();
        _ = Services.GetRequiredService<PersistCreatedPostgresCluster>();
        _ = Services.GetRequiredService<PersistUpdatedPostgresCluster>();
        _ = Services.GetRequiredService<BeginPostgresClusterDeletion>();
        _ = Services.GetRequiredService<FinalizePostgresClusterDeletion>();
        _ = Services.GetRequiredService<CreatePostgresCredential>();
        _ = Services.GetRequiredService<LoadPostgresCredential>();
        _ = Services.GetRequiredService<RotatePostgresCredential>();
        _ = Services.GetRequiredService<PersistRotatedPostgresCredential>();
        _ = Services.GetRequiredService<ResolvePostgresClusterCredentials>();
        _ = Services.GetRequiredService<PostgresResourceDeploymentAdapter>();
    }

    [Fact]
    public async Task Create_PersistsLogicalResourceEncryptedCredentialsAndDeploymentAtomically()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());

        var result = await Mediator.Send(PostgresTestData.CreatePostgresClusterRequest(resourceGroup.Id));

        var response = result.AssertCreated();
        var savedCluster = await DbContext.Postgres.Find(cluster => cluster.Id == response.Id).SingleAsync();
        Assert.Equal(resourceGroup.Id, savedCluster.ResourceGroupId);
        Assert.Equal(17, savedCluster.Spec.Version);
        Assert.Equal(PostgresTestData.DefaultStorageProfileId, savedCluster.Spec.StorageProfileId);
        Assert.Equal(1, savedCluster.Revision);
        Assert.IsType<ActivePostgresClusterLifecycle>(savedCluster.Lifecycle);
        Assert.IsType<DirectPostgresProvisioning>(savedCluster.Provisioning);
        Assert.Equal(0, savedCluster.PlanningFence);

        var credential = await Credentials.Find(
                ForCluster(savedCluster.Id) & Builders<Secret>.Filter.Eq(
                    item => item.TenantId,
                    PostgresTestData.TenantId))
            .SingleAsync();
        Assert.Equal(1, credential.CurrentVersion);
        var version = await Versions.Find(item => item.SecretId == credential.Id).SingleAsync();
        Assert.NotEmpty(version.Value.Ciphertext);
        Assert.Equal(
            KubernetesSecretType.BasicAuthentication,
            Assert.IsType<ProviderManagedSecret>(credential.Management).KubernetesType);
        Assert.Equal(savedCluster.Id, Assert.Single(credential.Bindings).Consumer.ResourceId);
        Assert.Equal(
            0,
            await DbContext.Database
                .GetCollection<BsonDocument>("PostgresCredentials")
                .CountDocumentsAsync(new BsonDocument()));

        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.TenantId == PostgresTestData.TenantId &&
                item.ResourceType == PostgresResourceDeployment.ResourceType.Value &&
                item.ResourceId == savedCluster.Id)
            .SingleAsync();
        Assert.Equal(PostgresTestData.DefaultDeploymentTargetId, deployment.ResolvedPlacement.DeploymentTargetId);
        Assert.Equal("standard", deployment.ResolvedPlacement.Storage!.StorageClassName);
        Assert.Equal(PostgresTestData.DefaultStorageProfileId, deployment.ResolvedPlacement.Storage.StorageProfileId);
        Assert.Equal(1, deployment.DesiredGeneration);
        var registration = await DbContext.ResourceRegistrations
            .Find(item => item.ResourceId == savedCluster.Id)
            .SingleAsync();
        Assert.Equal(PostgresResourceDeployment.ResourceType.Value, registration.ResourceTypeId);
        Assert.Equal(resourceGroup.Id, registration.ResourceGroupId);

        var persistedDocuments = await DbContext.Database
            .GetCollection<BsonDocument>("SecretVersions")
            .Find(FilterDefinition<BsonDocument>.Empty)
            .ToListAsync();
        var outboxDocuments = await DbContext.OutboxMessages.Find(_ => true).ToListAsync();
        Assert.DoesNotContain("postgres-secret", persistedDocuments.Single().ToJson(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            outboxDocuments,
            message => message.PayloadJson.Contains("postgres-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_RejectsDuplicateNameWithinTenant()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var request = PostgresTestData.CreatePostgresClusterRequest(resourceGroup.Id, "orders-db");

        _ = (await Mediator.Send(request)).AssertCreated();
        var duplicate = await Mediator.Send(request);
        var rejected = Assert.IsType<CreatePostgresClusterOutcome.CreatePostgresClusterRejected>(
            duplicate.AssertSuccess());

        Assert.IsType<CreatePostgresClusterError.CreateNameAlreadyExists>(rejected.Item);
    }

    [Fact]
    public async Task PlanningFenceRejectsStaleMutationWithoutChangingRootOrOutbox()
    {
        var (current, _) = await CreateClusterAsync();
        var messagesBefore = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        await DbContext.Postgres.UpdateOneAsync(
            item => item.Id == current.Id,
            Builders<PostgresCluster>.Update.Inc(item => item.PlanningFence, 1));
        var persist = Services.GetRequiredService<PersistUpdatedPostgresCluster>();
        var outcome = await DbContext.RunOutcomeInTransactionAsync<bool>(async (transaction, ct) =>
        {
            var result = await persist.Invoke(
                new PersistUpdatedPostgresClusterRequest(
                    current,
                    current.UpdateDesiredState(2, 30, current.Spec.ReplicationMode),
                    null),
                transaction.Session,
                ct);
            return transaction.Commit(result.IsPostgresError);
        });

        Assert.True(outcome);
        var persisted = await DbContext.Postgres.Find(item => item.Id == current.Id).SingleAsync();
        Assert.Equal(1, persisted.PlanningFence);
        Assert.Equal(current.Revision, persisted.Revision);
        Assert.Equal(current.Spec, persisted.Spec);
        Assert.Equal(messagesBefore, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task PersistUpdate_RejectsRename()
    {
        var (current, _) = await CreateClusterAsync();
        var replacement = new PostgresCluster(
            current.Id,
            current.TenantId,
            "renamed",
            current.ResourceGroupId,
            current.Spec,
            current.Revision,
            current.Lifecycle,
            current.Provisioning,
            current.PlanningFence);
        var persistUpdated = Services.GetRequiredService<PersistUpdatedPostgresCluster>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DbContext.RunOutcomeInTransactionAsync<Unit>(async (transaction, cancellationToken) =>
            {
                _ = await persistUpdated.Invoke(
                    new PersistUpdatedPostgresClusterRequest(current, replacement, null),
                    transaction.Session,
                    cancellationToken);
                return transaction.Commit(Unit.Value);
            }));
    }

    [Fact]
    public async Task NameIndexAllowsSameNameInAnotherTenantAndAnotherKind()
    {
        var otherTenantId = "507f1f77bcf86cd799439010";
        var clusters = DbContext.Database.GetCollection<BsonDocument>("Postgres");
        await clusters.InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId(),
                ["TenantId"] = PostgresTestData.TenantId,
                ["Name"] = "shared-name",
            });
        await clusters.InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId(),
                ["TenantId"] = otherTenantId,
                ["Name"] = "shared-name",
            });

        var redis = DbContext.Database.GetCollection<BsonDocument>("RedisServices");
        await redis.InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = ObjectId.GenerateNewId(),
                ["TenantId"] = PostgresTestData.TenantId,
                ["Name"] = "shared-name",
            });

        Assert.Equal(2L, await clusters.CountDocumentsAsync(new BsonDocument("Name", "shared-name")));
        Assert.Equal(1L, await redis.CountDocumentsAsync(new BsonDocument("Name", "shared-name")));
    }

    [Fact]
    public async Task Update_ChangesLogicalSpecAndAdvancesDeploymentGeneration()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var updateRequest = new UpdatePostgresClusterRequest(
            cluster.Id,
            new UpdatePostgresClusterRequestBody(
                cluster.Revision,
                FSharpOption<int>.Some(3),
                FSharpOption<int>.Some(25),
                FSharpOption<string>.None,
                null),
            PostgresTestData.TenantId,
            user: PostgresTestData.User);

        var result = await Mediator.Send(updateRequest);

        var response = result.AssertUpdated();
        Assert.Equal(cluster.Id, response.Id);
        var updated = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.Equal(3, updated.Spec.Instances);
        Assert.Equal(25, updated.Spec.Storage);
        Assert.Equal(2, updated.Revision);
        var updatedDeployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == deployment.Id)
            .SingleAsync();
        Assert.Equal(2, updatedDeployment.DesiredGeneration);
        Assert.Equal(updated.Spec.Instances, updatedDeployment.FixedReplicas);
        Assert.Equal(updated.Revision, updatedDeployment.ResourceRevision);
        Assert.Equal(
            deployment.ResolvedPlacement.DeploymentTargetId,
            updatedDeployment.ResolvedPlacement.DeploymentTargetId);
        Assert.Equal(deployment.ResolvedPlacement.Compute, updatedDeployment.ResolvedPlacement.Compute);
    }

    /// <summary>The operator refuses to shrink a disk, so a smaller size would only release quota.</summary>
    [Fact]
    public async Task Update_refuses_a_smaller_disk_and_changes_nothing()
    {
        var (cluster, deployment) = await CreateClusterAsync();

        var outcome = (await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.Some(3),
                    FSharpOption<int>.Some(cluster.Spec.Storage - 1),
                    FSharpOption<string>.None,
                    null),
                PostgresTestData.TenantId,
                user: PostgresTestData.User))).AssertSuccess();

        var rejected = Assert.IsType<UpdatePostgresClusterOutcome.UpdatePostgresClusterRejected>(outcome).Item;
        var problem = PostgresHttpMappings.mapUpdateError(rejected);
        Assert.Equal((int)HttpStatusCode.UnprocessableEntity, problem.StatusCode);
        Assert.Equal("postgres.storage-shrink-unsupported", problem.Code);
        Assert.Equal(cluster.Id, problem.Extensions["clusterId"]);
        var saved = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.Equal(cluster.Revision, saved.Revision);
        Assert.Equal(cluster.Spec.Instances, saved.Spec.Instances);
        Assert.Equal(cluster.Spec.Storage, saved.Spec.Storage);
        var placement = await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync();
        Assert.Equal(deployment.DesiredGeneration, placement.DesiredGeneration);
    }

    [Fact]
    public async Task An_existing_cluster_is_changed_and_deleted_while_the_target_takes_nothing_new()
    {
        var (cluster, _) = await CreateClusterAsync();
        Services.GetRequiredService<TestDeploymentTargetLookup>().RejectNewWorkloads = true;

        _ = (await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.Some(3),
                    FSharpOption<int>.Some(25),
                    FSharpOption<string>.None,
                    null),
                PostgresTestData.TenantId,
                user: PostgresTestData.User))).AssertUpdated();
        var updated = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.Equal(3, updated.Spec.Instances);

        var deleted = await Mediator.Send(
            new DeletePostgresClusterRequest(cluster.Id, PostgresTestData.TenantId, user: PostgresTestData.User));
        Assert.True(
            Assert.IsAssignableFrom<DeletePostgresClusterOutcome>(deleted.Value).IsPostgresClusterDeletionAccepted);
    }

    [Fact]
    public async Task Create_and_update_synchronous_ha_preserve_replica_and_resource_revision_metadata()
    {
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var original = PostgresTestData.CreatePostgresClusterRequest(group.Id);
        var body = original.Body;
        var created = (await Mediator.Send(
            new CreatePostgresClusterRequest(
                new CreatePostgresClusterRequestBody(
                    body.Name,
                    body.ResourceGroupId,
                    body.Version,
                    FSharpOption<int>.Some(3),
                    body.Storage,
                    body.StorageProfileId,
                    body.ComputeProfileId,
                    body.Password,
                    body.Placement,
                    FSharpOption<PostgresReplicationMode>.Some(PostgresReplicationMode.SynchronousHa)),
                original.TenantId,
                user: PostgresTestData.User))).AssertCreated();
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == created.Id).SingleAsync();
        Assert.Equal(3, placement.FixedReplicas);
        Assert.Equal(1, placement.ResourceRevision);
        var updated = (await Mediator.Send(
            new UpdatePostgresClusterRequest(
                created.Id,
                new UpdatePostgresClusterRequestBody(1, FSharpOption<int>.Some(4), null, null, null),
                original.TenantId,
                user: PostgresTestData.User))).AssertUpdated();
        placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == created.Id).SingleAsync();
        Assert.Equal(4, placement.FixedReplicas);
        Assert.Equal(2, placement.ResourceRevision);
        Assert.Equal(2, placement.DesiredGeneration);
        Assert.Equal(4, updated.Placement.FixedReplicas);
    }

    [Fact]
    public async Task Update_StaleRevisionDoesNotChangeCapacityQuotaDeploymentOrOutbox()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var request = new UpdatePostgresClusterRequest(
            cluster.Id,
            new UpdatePostgresClusterRequestBody(
                cluster.Revision,
                FSharpOption<int>.Some(3),
                FSharpOption<int>.Some(25),
                FSharpOption<string>.None,
                null),
            PostgresTestData.TenantId,
            user: PostgresTestData.User);
        _ = (await Mediator.Send(request)).AssertUpdated();
        var messagesBefore = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        var usageCollection = DbContext.Database.GetCollection<TenantQuotaUsage>("TenantQuotaUsages");
        var usageBefore = await usageCollection.Find(item => item.TenantId == cluster.TenantId).SingleAsync();

        var rejected = Assert.IsType<UpdatePostgresClusterOutcome.UpdatePostgresClusterRejected>(
            (await Mediator.Send(
                new UpdatePostgresClusterRequest(
                    cluster.Id,
                    new UpdatePostgresClusterRequestBody(
                        cluster.Revision,
                        FSharpOption<int>.Some(8),
                        FSharpOption<int>.Some(50),
                        FSharpOption<string>.None,
                        null),
                    cluster.TenantId,
                    user: PostgresTestData.User))).AssertSuccess());
        Assert.IsType<UpdatePostgresClusterError.UpdateConflict>(rejected.Item);
        var saved = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        var savedDeployment = await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync();
        Assert.Equal(2, saved.Revision);
        Assert.Equal(3, saved.Spec.Instances);
        Assert.Equal(25, saved.Spec.Storage);
        Assert.Equal(2, savedDeployment.DesiredGeneration);
        Assert.Equal(messagesBefore, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
        var usageAfter = await usageCollection.Find(item => item.TenantId == cluster.TenantId).SingleAsync();
        Assert.Equal(usageBefore.Values, usageAfter.Values);
    }

    [Fact]
    public async Task Update_ConcurrentSameRevisionCommitsOneMutationAndOutbox()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var outcomes = await Task.WhenAll(
            new[] { 25, 30 }.Select(storage => Mediator.Send(
                new UpdatePostgresClusterRequest(
                    cluster.Id,
                    new UpdatePostgresClusterRequestBody(
                        cluster.Revision,
                        FSharpOption<int>.None,
                        FSharpOption<int>.Some(storage),
                        FSharpOption<string>.None,
                        null),
                    cluster.TenantId,
                    user: PostgresTestData.User))));
        var results = outcomes.Select(result => result.AssertSuccess()).ToArray();
        Assert.Single(results.OfType<UpdatePostgresClusterOutcome.PostgresClusterUpdated>());
        var rejected = Assert.Single(results.OfType<UpdatePostgresClusterOutcome.UpdatePostgresClusterRejected>());
        Assert.IsType<UpdatePostgresClusterError.UpdateConflict>(rejected.Item);
        var saved = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.Equal(2, saved.Revision);
        Assert.Equal(cluster.Spec.Instances, saved.Spec.Instances);
        Assert.Contains(saved.Spec.Storage, new[] { 25, 30 });
        Assert.Equal(
            2,
            (await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync())
            .DesiredGeneration);
        Assert.Equal(
            1,
            await DbContext.OutboxMessages.CountDocumentsAsync(item =>
                item.EventType == "pole.postgres/v1/postgres-cluster-updated"));
        var usage = await DbContext.Database
            .GetCollection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(item => item.TenantId == cluster.TenantId)
            .SingleAsync();
        Assert.Equal(1, QuotaValues.GetValue(usage.Values, WorkloadInstancesQuota.QuotaKey));
    }

    [Fact]
    public async Task Update_ComputeOnlyPreservesTheLatestCapacity()
    {
        var (cluster, _) = await CreateClusterAsync();
        _ = (await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.Some(3),
                    FSharpOption<int>.Some(25),
                    FSharpOption<string>.None,
                    null),
                cluster.TenantId,
                user: PostgresTestData.User))).AssertUpdated();
        var profile = CreateComputeProfile(requestedCpuMillis: 600, requestedMemoryMi: 700);
        await DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(profile);
        _ = (await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision + 1,
                    FSharpOption<int>.None,
                    FSharpOption<int>.None,
                    FSharpOption<string>.Some(profile.Id),
                    null),
                cluster.TenantId,
                user: PostgresTestData.User))).AssertUpdated();
        var saved = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.Equal(3, saved.Spec.Instances);
        Assert.Equal(25, saved.Spec.Storage);
        Assert.Equal(3, saved.Revision);
    }

    [Fact]
    public async Task Update_WithComputeProfile_AdoptsItsValuesAndQuotaRequests()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var profile = CreateComputeProfile(requestedCpuMillis: 600, requestedMemoryMi: 700);
        await DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(profile);

        var result = await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.Some(2),
                    FSharpOption<int>.None,
                    FSharpOption<string>.Some(profile.Id),
                    null),
                PostgresTestData.TenantId,
                user: PostgresTestData.User));

        _ = result.AssertUpdated();
        var updatedDeployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == deployment.Id)
            .SingleAsync();
        Assert.Equal(profile.Id, updatedDeployment.ResolvedPlacement.Compute.ComputeProfileId);
        Assert.Equal(600, updatedDeployment.ResolvedPlacement.Compute.Requests.CpuMillis);
        Assert.Equal(700, updatedDeployment.ResolvedPlacement.Compute.Requests.MemoryMi);
    }

    [Fact]
    public async Task Update_WithCurrentComputeProfileId_KeepsPlacementValues()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var currentProfile = PostgresTestData.SeedComputeProfile();
        var updatedProfile = currentProfile.Reconfigure(
            "Renamed compute",
            currentProfile.Description,
            currentProfile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            currentProfile.TenantAccess,
            currentProfile.TargetMappings,
            currentProfile.IsEnabled,
            currentProfile.IsDefault,
            currentProfile.UpdatedAtUtc.AddMinutes(1));
        await DbContext.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .ReplaceOneAsync(profile => profile.Id == currentProfile.Id, updatedProfile);

        var result = await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.None,
                    FSharpOption<int>.None,
                    FSharpOption<string>.Some(currentProfile.Id),
                    null),
                PostgresTestData.TenantId,
                user: PostgresTestData.User));

        _ = result.AssertUpdated();
        var updatedDeployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == deployment.Id)
            .SingleAsync();
        Assert.Equal(
            deployment.ResolvedPlacement.Compute.ToBsonDocument(),
            updatedDeployment.ResolvedPlacement.Compute.ToBsonDocument());
    }

    [Fact]
    public async Task Create_RejectsRuntimeClassComputeForCloudNativePgBeforePersistence()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var profile = CreateComputeProfile(runtimeClassName: "kata");
        await DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(profile);
        var request = new CreatePostgresClusterRequest(
            new CreatePostgresClusterRequestBody(
                "postgres-runtime-class",
                resourceGroup.Id,
                17,
                FSharpOption<int>.Some(1),
                FSharpOption<int>.Some(10),
                PostgresTestData.DefaultStorageProfileId,
                FSharpOption<string>.Some(profile.Id),
                "postgres-secret",
                FSharpOption<PlacementRequest>.None,
                null),
            PostgresTestData.TenantId,
            user: PostgresTestData.User);

        var result = await Mediator.Send(request);

        var outcome = result.AssertSuccess();
        var error = Assert.IsType<CreatePostgresClusterOutcome.CreatePostgresClusterRejected>(outcome).Item;
        _ = Assert.IsType<CreatePostgresClusterError.CreateState>(error).Item;
        Assert.Equal(0, await DbContext.Postgres.CountDocumentsAsync(_ => true));
        Assert.Equal(0, await Credentials.CountDocumentsAsync(_ => true));
        Assert.Equal(0, await DbContext.ResourceDeployments.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Update_RejectsRuntimeClassComputeForCloudNativePgBeforeMutation()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var profile = CreateComputeProfile(runtimeClassName: "kata");
        await DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(profile);

        var result = await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.Some(2),
                    FSharpOption<int>.None,
                    FSharpOption<string>.Some(profile.Id),
                    null),
                PostgresTestData.TenantId,
                user: PostgresTestData.User));

        var outcome = result.AssertSuccess();
        var error = Assert.IsType<UpdatePostgresClusterOutcome.UpdatePostgresClusterRejected>(outcome).Item;
        var state = Assert.IsType<UpdatePostgresClusterError.UpdateState>(error).Item;
        Assert.IsType<UpdatePostgresClusterStateError.PostgresClusterComputeRuntimeClassUnsupported>(state);
        var unchangedCluster = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        var unchangedDeployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == deployment.Id)
            .SingleAsync();
        Assert.Equal(cluster.Revision, unchangedCluster.Revision);
        Assert.Equal(deployment.Revision, unchangedDeployment.Revision);
        Assert.Equal(deployment.ResolvedPlacement.Compute, unchangedDeployment.ResolvedPlacement.Compute);
    }

    [Fact]
    public async Task PasswordRotation_ReencryptsCredentialAndAdvancesDeploymentGeneration()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var before = await Credentials.Find(ForCluster(cluster.Id)).SingleAsync();

        var result = await Mediator.Send(
            new UpdatePostgresClusterPasswordRequest(
                cluster.Id,
                new UpdatePostgresClusterPasswordRequestBody("rotated-secret"),
                PostgresTestData.TenantId,
                user: PostgresTestData.User));

        var response = result.AssertPasswordUpdated();
        Assert.Equal(cluster.Id, response.Id);
        Assert.Equal(deployment.Id, response.Placement.DeploymentId);
        Assert.Equal(2, response.Placement.DesiredGeneration);
        var after = await Credentials.Find(ForCluster(cluster.Id)).SingleAsync();
        Assert.Equal(2, after.CurrentVersion);
        var immutableBefore
            = await Versions.Find(item => item.SecretId == before.Id && item.Version == 1).SingleAsync();
        var rotatedVersion = await Versions.Find(item => item.SecretId == before.Id && item.Version == 2).SingleAsync();
        Assert.False(immutableBefore.Value.Ciphertext.SequenceEqual(rotatedVersion.Value.Ciphertext));
        Assert.Equal(2, await Versions.CountDocumentsAsync(item => item.SecretId == before.Id));
        var managedValues = await Services.GetRequiredService<ReadManagedSecret>()(
            PostgresTestData.TenantId,
            new ManagedSecretOwner("pole/postgresql", cluster.Id, ManagedSecretPurposes.Credentials),
            default);
        var values = Assert.IsType<ManagedSecretValues>(managedValues.Value);
        Assert.Equal("postgres", values.Values["username"]);
        Assert.Equal("rotated-secret", values.Values["password"]);
        var updatedDeployment = await DbContext.ResourceDeployments
            .Find(item => item.Id == deployment.Id)
            .SingleAsync();
        Assert.Equal(2, updatedDeployment.DesiredGeneration);

        var rawCredential = await DbContext.Database
            .GetCollection<BsonDocument>("SecretVersions")
            .Find(
                Builders<BsonDocument>.Filter.Eq("SecretId", before.Id) &
                Builders<BsonDocument>.Filter.Eq("Version", 2))
            .SingleAsync();
        Assert.DoesNotContain("rotated-secret", rawCredential.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedCombinedRotationLeavesSecretVersionDeploymentAndOutboxUnchanged()
    {
        var (cluster, deployment) = await CreateClusterAsync();
        var before = await Credentials.Find(ForCluster(cluster.Id)).SingleAsync();
        var outboxCount = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        var result = await Mediator.Send(
            new UpdatePostgresClusterPasswordRequest(
                cluster.Id,
                new UpdatePostgresClusterPasswordRequestBody(new string('é', 32768)),
                PostgresTestData.TenantId,
                user: PostgresTestData.User));
        var rejected = Assert
            .IsType<UpdatePostgresClusterPasswordOutcome.UpdatePostgresClusterPasswordRejected>(result.AssertSuccess())
            .Item;
        var credentialError = Assert.IsType<UpdatePostgresClusterPasswordError.PasswordCredential>(rejected).Item;
        Assert.IsType<PostgresCredentialError.PostgresCredentialValuesTooLarge>(credentialError);
        var after = await Credentials.Find(ForCluster(cluster.Id)).SingleAsync();
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.CurrentVersion, after.CurrentVersion);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(1, await Versions.CountDocumentsAsync(version => version.SecretId == before.Id));
        Assert.Equal(
            deployment.DesiredGeneration,
            (await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync())
            .DesiredGeneration);
        Assert.Equal(outboxCount, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task ConnectionString_UsesAppliedEndpointAndDecryptedCredential()
    {
        var (cluster, deployment) = await CreateClusterAsync(password: "report-secret");
        const string host = "postgres-rw.target-b.svc.cluster.local";
        await DbContext.MarkAppliedAsync(deployment, host);

        var result = await Mediator.Send(
            new GetPostgresClusterConnectionStringRequest(
                cluster.Id,
                PostgresTestData.TenantId,
                user: PostgresTestData.User));

        var response = result.AssertConnectionString();
        Assert.Equal(
            $"Host={host};Port=5432;Database=postgres;Username=postgres;Password=report-secret;SSL Mode=Disable",
            response.ConnectionString);
    }

    [Fact]
    public async Task Audit_RecordsEachAcceptedChangeOnceWithoutPasswordsOrConnectionStrings()
    {
        const string initialPassword = "audit-initial-password-5b1e";
        const string rotatedPassword = "audit-rotated-password-0c7d";
        var (cluster, _) = await CreateClusterAsync(password: initialPassword);
        const string host = "postgres-rw.audit.svc.cluster.local";

        var stale = await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(cluster.Revision + 5, FSharpOption<int>.Some(3), null, null, null),
                PostgresTestData.TenantId,
                PostgresTestData.User));
        Assert.IsType<UpdatePostgresClusterOutcome.UpdatePostgresClusterRejected>(stale.Value);
        _ = (await Mediator.Send(
            new UpdatePostgresClusterRequest(
                cluster.Id,
                new UpdatePostgresClusterRequestBody(
                    cluster.Revision,
                    FSharpOption<int>.Some(3),
                    FSharpOption<int>.Some(25),
                    null,
                    FSharpOption<PostgresReplicationMode>.Some(PostgresReplicationMode.SynchronousHa)),
                PostgresTestData.TenantId,
                PostgresTestData.User))).AssertUpdated();
        _ = (await Mediator.Send(
            new UpdatePostgresClusterPasswordRequest(
                cluster.Id,
                new UpdatePostgresClusterPasswordRequestBody(rotatedPassword),
                PostgresTestData.TenantId,
                PostgresTestData.User))).AssertPasswordUpdated();
        await DbContext.MarkAppliedAsync(
            await DbContext.ResourceDeployments.Find(item => item.ResourceId == cluster.Id).SingleAsync(),
            host);
        for (var read = 0; read < 2; read++)
        {
            var disclosed = await Mediator.Send(
                new GetPostgresClusterConnectionStringRequest(
                    cluster.Id,
                    PostgresTestData.TenantId,
                    PostgresTestData.User));
            Assert.Contains(rotatedPassword, disclosed.AssertConnectionString().ConnectionString);
        }

        // MarkAppliedAsync dates the placement ahead of the clock, so deletion is checked on a second cluster.
        var deleted = await Mediator.Send(
            PostgresTestData.CreatePostgresClusterRequest(cluster.ResourceGroupId, "postgres-deleted"));
        var deletedId = deleted.AssertCreated().Id;
        _ = (await Mediator.Send(
                new DeletePostgresClusterRequest(deletedId, PostgresTestData.TenantId, PostgresTestData.User)))
            .AssertDeletionAccepted();
        _ = await Mediator.Send(
            new DeletePostgresClusterRequest(deletedId, PostgresTestData.TenantId, PostgresTestData.User));
        Assert.Equal(
            ["pole/postgresql.created", "pole/postgresql.deletion-requested"],
            (await DbContext.Database
                .GetCollection<TenantAuditRecord>("TenantAuditRecords")
                .Find(record => record.Subjects.Any(subject => subject.Id == deletedId))
                .SortBy(record => record.OccurredAtUtc)
                .ThenBy(record => record.Id)
                .ToListAsync()).Select(record => record.ActionId));

        var records = await DbContext.Database
            .GetCollection<TenantAuditRecord>("TenantAuditRecords")
            .Find(record => record.Subjects.Any(subject => subject.Id == cluster.Id))
            .SortBy(record => record.OccurredAtUtc)
            .ThenBy(record => record.Id)
            .ToListAsync();
        Assert.Equal(
            [
                "pole/postgresql.created",
                "pole/postgresql.updated",
                "pole/postgresql.password-changed",
                "pole/postgresql.connection-string-read",
                "pole/postgresql.connection-string-read",
            ],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(
                    new UserAuditActorRecord(PostgresTestData.User.UserId, PostgresTestData.User.Email),
                    record.Actor);
                Assert.Equal(
                    new AuditSubjectRecord("pole/postgresql", cluster.Id, cluster.Name, cluster.ResourceGroupId, null),
                    Assert.Single(record.Subjects));
            });
        Assert.Contains(new AuditChangeRecord("instances", new AuditChangeValuesRecord(null, "1")), records[0].Changes);
        Assert.Contains(new AuditChangeRecord("version", new AuditChangeValuesRecord(null, "17")), records[0].Changes);
        Assert.Contains(
            new AuditChangeRecord("storage.profile", new AuditChangeValuesRecord(null, "Standard")),
            records[0].Changes);
        Assert.Equal(
            [
                new AuditChangeRecord("instances", new AuditChangeValuesRecord("1", "3")),
                new AuditChangeRecord("storage.sizeGb", new AuditChangeValuesRecord("10", "25")),
                new AuditChangeRecord("replicationMode", new AuditChangeValuesRecord("Asynchronous", "SynchronousHa")),
            ],
            records[1].Changes);
        Assert.All(records.Skip(2), record => Assert.Empty(record.Changes));
        Assert.Equal(AuditRecordVisibility.Administrators, records[3].Visibility);
        Assert.Equal(AuditRecordVisibility.ResourceReaders, records[2].Visibility);

        var stored = (await DbContext.Database
                .GetCollection<BsonDocument>("TenantAuditRecords")
                .Find(FilterDefinition<BsonDocument>.Empty)
                .ToListAsync()).Select(document => document.ToJson())
            .ToArray();
        Assert.DoesNotContain(stored, json => json.Contains(initialPassword, StringComparison.Ordinal));
        Assert.DoesNotContain(stored, json => json.Contains(rotatedPassword, StringComparison.Ordinal));
        Assert.DoesNotContain(stored, json => json.Contains(host, StringComparison.Ordinal));
    }

    [Fact]
    public void CredentialRequests_RequireTheAdministratorCredentialPermissions()
    {
        Assert.Equal(
            PostgresPermissions.CredentialsRead,
            TenantPermissionDeclarations.Of(typeof(GetPostgresClusterConnectionStringRequest)));
        Assert.Equal(
            PostgresPermissions.CredentialsRotate,
            TenantPermissionDeclarations.Of(typeof(UpdatePostgresClusterPasswordRequest)));
        Assert.All(
            PostgresPermissions.Set.Permissions.Where(permission => permission.Id.Contains(".credentials.")),
            permission => Assert.Equal(TenantRole.Admin, permission.DefaultRole));
    }

    [Fact]
    public async Task Delete_MarksLogicalResourceAndRequestsDeploymentDeletion()
    {
        var (cluster, deployment) = await CreateClusterAsync();

        var result = await Mediator.Send(
            new DeletePostgresClusterRequest(cluster.Id, PostgresTestData.TenantId, user: PostgresTestData.User));

        _ = result.AssertDeletionAccepted();
        var deleting = await DbContext.Postgres.Find(item => item.Id == cluster.Id).SingleAsync();
        Assert.IsType<DeletingPostgresClusterLifecycle>(deleting.Lifecycle);
        Assert.Equal(2, deleting.Revision);
        Assert.Equal(
            ResourceDeploymentOperation.Delete,
            (await DbContext.ResourceDeployments.Find(item => item.Id == deployment.Id).SingleAsync())
            .DesiredOperation);
        Assert.Equal(1, await Credentials.CountDocumentsAsync(ForCluster(cluster.Id)));
    }

    [Fact]
    public async Task FinalizeDeletion_IsTenantScoped_AtomicAndIdempotent()
    {
        var (cluster, _) = await CreateClusterAsync();
        _ = (await Mediator.Send(
                new DeletePostgresClusterRequest(cluster.Id, PostgresTestData.TenantId, user: PostgresTestData.User)))
            .AssertDeletionAccepted();

        var deployment = await DbContext.ResourceDeployments
            .Find(candidate => candidate.TenantId == PostgresTestData.TenantId &&
                candidate.ResourceType == PostgresResourceDeployment.ResourceType.Value &&
                candidate.ResourceId == cluster.Id)
            .SingleAsync();
        var startedAtUtc = deployment.UpdatedAtUtc.AddSeconds(1);
        var claimId = ObjectId.GenerateNewId().ToString();
        var deletedDeployment = deployment
            .Start(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Delete,
                claimId,
                startedAtUtc,
                startedAtUtc.AddMinutes(1))
            .Complete(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Delete,
                claimId,
                [],
                startedAtUtc.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            candidate => candidate.Id == deployment.Id,
            deletedDeployment);

        var finalize = Services.GetRequiredService<FinalizePostgresClusterDeletion>();
        var foreignTenantResult = await finalize.Invoke(
            ObjectId.GenerateNewId().ToString(),
            cluster.Id,
            CancellationToken.None);

        Assert.True(foreignTenantResult.IsPostgresSuccess);
        Assert.Equal(1L, await DbContext.Postgres.CountDocumentsAsync(candidate => candidate.Id == cluster.Id));
        Assert.Equal(1L, await Credentials.CountDocumentsAsync(ForCluster(cluster.Id)));
        Assert.Equal(0L, await DbContext.CountOutboxMessagesAsync("pole.postgres/v1/postgres-cluster-deleted"));

        var result = await finalize.Invoke(PostgresTestData.TenantId, cluster.Id, CancellationToken.None);
        var repeated = await finalize.Invoke(PostgresTestData.TenantId, cluster.Id, CancellationToken.None);

        Assert.True(result.IsPostgresSuccess);
        Assert.True(repeated.IsPostgresSuccess);
        Assert.Equal(0L, await DbContext.Postgres.CountDocumentsAsync(candidate => candidate.Id == cluster.Id));
        Assert.Equal(0L, await Credentials.CountDocumentsAsync(ForCluster(cluster.Id)));
        Assert.Equal(0L, await Versions.CountDocumentsAsync(_ => true));
        Assert.Equal(
            0L,
            await DbContext.ResourceDeployments.CountDocumentsAsync(candidate =>
                candidate.TenantId == PostgresTestData.TenantId &&
                candidate.ResourceType == PostgresResourceDeployment.ResourceType.Value &&
                candidate.ResourceId == cluster.Id));
        Assert.Equal(
            0L,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(registration =>
                registration.ResourceId == cluster.Id));
        Assert.Equal(1L, await DbContext.CountOutboxMessagesAsync("pole.postgres/v1/postgres-cluster-deleted"));
    }

    [Fact]
    public async Task Create_ReturnsValidationFailure_WhenComputeProfileIdIsMalformed()
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var request = new CreatePostgresClusterRequest(
            new CreatePostgresClusterRequestBody(
                "postgres-invalid-resources",
                resourceGroup.Id,
                17,
                FSharpOption<int>.Some(1),
                FSharpOption<int>.Some(10),
                PostgresTestData.DefaultStorageProfileId,
                FSharpOption<string>.Some("not-an-object-id"),
                "postgres-secret",
                FSharpOption<PlacementRequest>.None,
                null),
            PostgresTestData.TenantId,
            user: PostgresTestData.User);

        var result = await Mediator.Send(request);

        var validation = result.AssertValidationRejected();
        Assert.Contains(
            validation.Errors.Keys,
            key => key.StartsWith("Body.ComputeProfileId", StringComparison.Ordinal));
        Assert.Equal(0, await Credentials.CountDocumentsAsync(_ => true));
        Assert.Equal(0, await DbContext.ResourceDeployments.CountDocumentsAsync(_ => true));
    }

    private async Task<(PostgresCluster Cluster, ResourceDeployment Deployment)> CreateClusterAsync(
        string password = "postgres-secret")
    {
        var resourceGroup = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        var result = await Mediator.Send(
            PostgresTestData.CreatePostgresClusterRequest(resourceGroup.Id, password: password));
        var response = result.AssertCreated();
        var cluster = await DbContext.Postgres.Find(item => item.Id == response.Id).SingleAsync();
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.TenantId == PostgresTestData.TenantId &&
                item.ResourceType == PostgresResourceDeployment.ResourceType.Value && item.ResourceId == cluster.Id)
            .SingleAsync();
        return (cluster, deployment);
    }

    private static ComputeProfile CreateComputeProfile(
        long requestedCpuMillis = 500,
        long requestedMemoryMi = 512,
        string? runtimeClassName = null) => ComputeProfileFactory.Create(
        "test-profile",
        "PostgreSQL compute",
        "PostgreSQL integration-test profile",
        ComputeProfileResourceRequirements.Create(
            ComputeProfileResourceQuantity.Create(requestedCpuMillis, requestedMemoryMi),
            ComputeProfileResourceQuantity.Create(2000, 2048)),
        ComputeArchitecture.Any,
        [],
        [PostgresResourceDeployment.ResourceType],
        AllTenantsComputeProfileAccess.Create(),
        [
            ComputeProfileTargetMapping.Create(
                PostgresTestData.DefaultDeploymentTargetId,
                runtimeClassName: runtimeClassName),
        ],
        isEnabled: true,
        isDefault: false,
        new ComputeProfileFactory.CreateOptions(
            ObjectId.GenerateNewId().ToString(),
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
}
