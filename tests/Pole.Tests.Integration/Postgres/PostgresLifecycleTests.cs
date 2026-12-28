// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Creation;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Features.StorageProfiles.Domain;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.GitOps;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Postgres;

[Collection(IntegrationTestCollection.Global2)]
public sealed class PostgresLifecycleTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private ReviewedAuthority? _authorization;
    private ReviewedAuthority authorization => _authorization ??= new ReviewedAuthority(Data.TenantId);

    protected override void ConfigureServices(IServiceCollection services)
    {
        NamedCatalogTestData.ConfigureIsolatedApi(services);
        services.AddSingleton<IGitOpsMutations>(authorization);
        services.AddSingleton<IGitLifecyclePlanGuard>(authorization);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consumer_deletion_preserves_git_owned_bindings_and_allows_unowned_bindings(bool gitOwned)
    {
        var resource = await Seed("PostgresCluster");
        var current = await Services.GetRequiredService<IMongoCollection<PostgresCluster>>()
            .Find(item => item.Id == resource.ResourceId)
            .SingleAsync();
        var group = await DbContext.ResourceGroups.Find(_ => true).SingleAsync();
        var secret = await ConsumerSecretDeletionTestData.InsertAsync(
            Fixture.Database,
            group,
            PostgresResourceDeployment.ResourceType,
            current.Id);
        if (gitOwned)
            authorization.Managed.Add(("SecretBinding", secret.Bindings.Single().Id));
        var events = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var result = await Services.GetRequiredService<BeginPostgresClusterDeletion>()
            .Invoke(
                new BeginPostgresClusterDeletionRequest(current, current.BeginDeletion(DateTime.UtcNow), null, null),
                session,
                default);
        if (gitOwned)
        {
            var error = Assert.IsType<PostgresOutcome<Unit, PostgresClusterDeletionConflict>.PostgresError>(result);
            Assert.Equal(PostgresMutationConflictReason.SecretBindingsRequireRemoval, error.Item.Reason);
            Assert.Equal(
                409,
                PostgresHttpMappings
                    .mapDeleteError(DeletePostgresClusterError.NewDeletePostgresClusterPersistence(error.Item))
                    .StatusCode);
        }
        else
        {
            Assert.IsType<PostgresOutcome<Unit, PostgresClusterDeletionConflict>.PostgresSuccess>(result);
        }

        await session.AbortTransactionAsync();
        Assert.Equal(events, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
        Assert.Equal(
            current.ToBsonDocument(),
            (await Services.GetRequiredService<IMongoCollection<PostgresCluster>>()
                .Find(item => item.Id == current.Id)
                .SingleAsync()).ToBsonDocument());
        if (gitOwned)
        {
            session.StartTransaction();
            var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>()
                .Single(item => item.Kind == "PostgresCluster");
            var snapshot = Assert.IsType<GitLifecycleResourceSnapshot>(
                (await provider.ReadLifecycleAsync(
                    new ReadLifecycleResourceRequest(current.TenantId, resource),
                    session,
                    default)).Value);
            Assert.IsType<GitLifecycleDependencyRetained>(
                Assert.IsType<DeclarationReadBlocked>(
                        (await provider.RemoveAsync(
                            new RemoveLifecycleResourceRequest(authorization.Authority, resource, snapshot.Version),
                            session,
                            default)).Value)
                    .Failure);
            await session.AbortTransactionAsync();
        }
    }

    [Fact]
    public async Task Removal_refuses_a_managed_database_even_when_it_is_claimed_during_the_removal()
    {
        var resource = await Seed("PostgresCluster");
        var clusters = Services.GetRequiredService<IMongoCollection<PostgresCluster>>();
        await clusters.UpdateOneAsync(
            item => item.Id == resource.ResourceId,
            Builders<PostgresCluster>.Update
                .Set(item => item.Spec.Instances, 3)
                .Set(item => item.Spec.ReplicationMode, PostgresReplicationMode.SynchronousHa));
        var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>()
            .Single(item => item.Kind == "PostgresCluster");
        using var session = await Fixture.Client.StartSessionAsync();

        // The claim commits after the snapshot of the removal transaction and before its first write.
        session.StartTransaction();
        var free = await ReadAsync();
        Assert.Empty(free.RetainedBy ?? []);
        var consumer = await ManagedDatabaseClaim.CreateAsync(Services, Fixture, Data, resource.ResourceId);
        var conflict = await Assert.ThrowsAnyAsync<MongoException>(() => RemoveAsync(free.Version));
        Assert.True(conflict.HasErrorLabel("TransientTransactionError"));
        await session.AbortTransactionAsync();

        // The retry sees the claim. The removal refuses by itself, also with the current versions.
        session.StartTransaction();
        var retained = await ReadAsync();
        Assert.Equal(GitLifecyclePresence.Active, retained.Presence);
        Assert.Equal([consumer], retained.RetainedBy);
        foreach (var version in new[] { retained.Version, free.Version })
            Assert.IsType<GitLifecycleDependencyRetained>(
                Assert.IsType<DeclarationReadBlocked>(await RemoveAsync(version)).Failure);
        await session.AbortTransactionAsync();
        Assert.IsType<ActivePostgresClusterLifecycle>(
            (await clusters.Find(item => item.Id == resource.ResourceId).SingleAsync()).Lifecycle);

        async Task<GitLifecycleResourceSnapshot> ReadAsync() => Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(Data.TenantId, resource),
                session,
                default)).Value);

        async Task<object?> RemoveAsync(DeclarationVersionToken expected) => (await provider.RemoveAsync(
            new RemoveLifecycleResourceRequest(authorization.Authority, resource, expected),
            session,
            default)).Value;
    }

    [Fact]
    public async Task Lifecycle_deletion_requires_an_explicit_reviewed_connection_set()
    {
        var resource = await Seed("PostgresCluster");
        var current = await Services.GetRequiredService<IMongoCollection<PostgresCluster>>()
            .Find(item => item.Id == resource.ResourceId)
            .SingleAsync();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var result = await Services.GetRequiredService<BeginPostgresClusterDeletion>()
            .Invoke(
                new BeginPostgresClusterDeletionRequest(
                    current,
                    current.BeginDeletion(DateTime.UtcNow),
                    authorization.Authority,
                    null),
                session,
                default);
        Assert.IsType<PostgresOutcome<Unit, PostgresClusterDeletionConflict>.PostgresError>(result);
        await session.AbortTransactionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostgreSQL_adoption_preserves_existing_credential_and_recovery_origin(bool restored)
    {
        var resource = await Seed("PostgresCluster");
        var resources = Services.GetRequiredService<IMongoCollection<PostgresCluster>>();
        var current = await resources.Find(item => item.Id == resource.ResourceId).SingleAsync();
        if (restored)
        {
            var origin = new PostgresRecoveryOrigin(
                Id(),
                Id(),
                "original-server",
                new PostgresTimeRecoveryTarget(DateTime.UtcNow.AddHours(-1).AddTicks(10)));
            await resources.UpdateOneAsync(
                item => item.Id == current.Id,
                Builders<PostgresCluster>.Update.Set(
                    item => item.Spec.Bootstrap,
                    new RecoveryPostgresBootstrap(origin)));
            current = await resources.Find(item => item.Id == resource.ResourceId).SingleAsync();
        }

        var group = await DbContext.ResourceGroups.Find(item => item.Id == current.ResourceGroupId).SingleAsync();
        var deployment = await DbContext.ResourceDeployments.Find(item => item.ResourceId == current.Id).SingleAsync();
        var computes = Services.GetRequiredService<IMongoCollection<ComputeProfile>>();
        var compute = await computes.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        var storage = await Services.GetRequiredService<IMongoCollection<StorageProfile>>()
            .Find(item => item.Id == TestData.DefaultStorageProfileId)
            .SingleAsync();
        var secrets = Services.GetRequiredService<IMongoCollection<Secret>>();
        var source = SecretFactory.CreateMetadata(
            Id(),
            group.TenantId,
            group.Id,
            group.DefaultIsolationScopeId,
            "bootstrap-source",
            "bootstrap",
            ["password"],
            DateTime.UtcNow);
        await secrets.InsertOneAsync(source);
        var owner = new ManagedSecretOwner("pole/postgresql", current.Id, ManagedSecretPurposes.Credentials);
        var prepared = Assert.IsType<PreparedManagedSecret>(
            (await Services.GetRequiredService<PrepareManagedSecret>()(
                new PrepareManagedSecretRequest(
                    group.TenantId,
                    Id(),
                    owner,
                    "existing-credential",
                    1,
                    new Dictionary<string, string> { ["username"] = "postgres", ["password"] = "retained-password" },
                    ManagedSecretKubernetesType.BasicAuthentication,
                    ManagedSecretSharingPolicy.Shareable),
                default)).Value);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<ManagedSecretMutationSucceeded>(
            (await Services.GetRequiredService<CreateBoundManagedSecret>()(
                new CreateBoundManagedSecretRequest(prepared, group.Id, group.DefaultIsolationScopeId, deployment.Id),
                session,
                default)).Value);
        await session.CommitTransactionAsync();
        var declaration = new CompiledDeclaration(
            resource.Address,
            DeclarationJson.Write(
                new
                {
                    resourceGroup = group.Name,
                    placement = new { computeProfile = compute.TechnicalName },
                    storage = new { sizeGb = 10, profile = storage.TechnicalName },
                    version = 17,
                    instances = 1,
                    bootstrapPassword = new { secret = source.Name, key = "password" },
                }),
            "hash",
            [],
            "postgres.yaml",
            1);
        var provider = Services.GetServices<IDeclarativeResourceProvider>()
            .Single(item => item.Kind == resource.Address.Kind);
        var references = new GitPreviewResolvedReference[]
        {
            new(new ResourceAddress("ResourceGroup", group.Name), group.Id),
            new(new ResourceAddress("Secret", source.Name), source.Id),
        };
        var baseline = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        session.StartTransaction();
        var previewOutcome = await ((IDeclarativeAdoptionPreviewProvider)provider).PreviewAdoptionAsync(
            new PreviewLifecycleAdoptionRequest(group.TenantId, declaration, current.Id, references),
            session,
            default);
        Assert.True(
            previewOutcome is GitLifecycleAdoptionPreview,
            previewOutcome.Value is DeclarationReadBlocked blocked ? blocked.Failure.ToString() : "Preview failed");
        var preview = Assert.IsType<GitLifecycleAdoptionPreview>(previewOutcome.Value);
        await session.CommitTransactionAsync();
        Assert.IsType<DirectPostgresProvisioning>(
            (await resources.Find(item => item.Id == current.Id).SingleAsync()).Provisioning);
        Assert.Equal(baseline, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
        foreach (var reference in preview.ResolvedReferences)
            authorization.References[reference.Address] = reference.ResourceId;
        var context = new GitMutationContext(
            group.TenantId,
            "source",
            "run",
            1,
            "https://example.invalid/source",
            new GitExecutionAuthority(1, 1, "worker", 1, new string('a', 40)));
        authorization.ExpectedEffect = GitLifecycleMutationEffect.Adopt;
        session.StartTransaction();
        var adopted = await ((IDeclarativeResourceAdoptionProvider)provider).AdoptAsync(
            new AdoptLifecycleResourceRequest(
                authorization.Authority,
                new GitOperationInput(context, declaration, DeclarationPhase.Prepare, current.Id),
                preview.Current.Version),
            session,
            default);
        Assert.IsType<GitLifecycleResourceAdopted>(adopted.Value);
        await session.CommitTransactionAsync();
        var configured = await resources.Find(item => item.Id == current.Id).SingleAsync();
        Assert.Equal(
            prepared.SecretId,
            Assert.IsType<ConfiguredPostgresProvisioning>(configured.Provisioning).Bootstrap.CredentialId);
        Assert.Equal(current.Spec, configured.Spec);
        Assert.Equal(
            Secret.MetadataOnlyVersion,
            (await secrets.Find(item => item.Id == source.Id).SingleAsync()).CurrentVersion);
        var credential = Assert.IsType<ManagedSecretValues>(
            (await Services.GetRequiredService<ReadManagedSecret>()(group.TenantId, owner, default)).Value);
        Assert.Equal("retained-password", credential.Values["password"]);
        Assert.Equal(1, credential.Version);
    }

    [Theory]
    [InlineData("PostgresCluster")]
    public async Task Workload_removal_is_atomic_with_quota_and_deployment_and_waits_for_finalization(string kind)
    {
        var resource = await Seed(kind);
        var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>().Single(item => item.Kind == kind);
        var usages = Services.GetRequiredService<IMongoCollection<TenantQuotaUsage>>();
        var initial = QuotaDomainFactory.CreateUsage(Data.TenantId, DateTime.UtcNow) with
        {
            Values = ImmutableList.Create(
                new QuotaValue(CpuQuota.QuotaKey, 250),
                new QuotaValue(RamQuota.QuotaKey, 256),
                new QuotaValue(StorageQuota.QuotaKey, 100)),
        };
        await usages.InsertOneAsync(initial);
        var baselineEvents = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var snapshot = Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(Data.TenantId, resource),
                session,
                default)).Value);
        Assert.Equal(GitLifecycleProtection.ProtectedData, snapshot.Protection);
        var request = new RemoveLifecycleResourceRequest(authorization.Authority, resource, snapshot.Version);
        Assert.IsType<GitLifecycleRemovalRequested>((await provider.RemoveAsync(request, session, default)).Value);
        await session.AbortTransactionAsync();
        Assert.Equal(baselineEvents, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
        Assert.Equal(initial.Values, (await usages.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Values);
        session.StartTransaction();
        Assert.Equal(
            GitLifecyclePresence.Active,
            Assert.IsType<GitLifecycleResourceSnapshot>(
                    (await provider.ReadLifecycleAsync(
                        new ReadLifecycleResourceRequest(Data.TenantId, resource),
                        session,
                        default)).Value)
                .Presence);
        Assert.IsType<GitLifecycleRemovalRequested>((await provider.RemoveAsync(request, session, default)).Value);
        await session.CommitTransactionAsync();
        Assert.True(await DbContext.OutboxMessages.CountDocumentsAsync(_ => true) > baselineEvents);
        var released = await usages.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.Equal(0, QuotaValues.GetValue(released.Values, CpuQuota.QuotaKey));
        Assert.Equal(90, QuotaValues.GetValue(released.Values, StorageQuota.QuotaKey));
        var eventCount = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        session.StartTransaction();
        var pending = Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(Data.TenantId, resource),
                session,
                default)).Value);
        Assert.Equal(GitLifecyclePresence.Deleting, pending.Presence);
        Assert.IsType<GitLifecycleRemovalRequested>(
            (await provider.RemoveAsync(
                request with
                {
                    Expected = pending.Version,
                },
                session,
                default)).Value);
        await session.CommitTransactionAsync();
        Assert.Equal(eventCount, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
        Assert.Equal(
            released.AdmissionRevision,
            (await usages.Find(item => item.TenantId == Data.TenantId).SingleAsync()).AdmissionRevision);
    }

    [Theory]
    [InlineData("PostgresCluster")]
    public async Task Changed_root_precondition_and_other_tenant_cannot_delete_workload(string kind)
    {
        var resource = await Seed(kind);
        var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>().Single(item => item.Kind == kind);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var current = Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(Data.TenantId, resource),
                session,
                default)).Value);
        Assert.IsType<GitLifecycleResourceAbsent>(
            (await provider.ReadLifecycleAsync(new ReadLifecycleResourceRequest(Id(), resource), session, default))
            .Value);
        var changed = new DeclarationVersionToken(
            current.Version
                .Documents
                .Select(item =>
                    item.DocumentId.StartsWith(kind + "/", StringComparison.Ordinal)
                        ? item with { Revision = item.Revision + 1 }
                        : item)
                .ToArray());
        Assert.IsType<DeclarationPreconditionsChanged>(
            (await provider.RemoveAsync(
                new RemoveLifecycleResourceRequest(authorization.Authority, resource, changed),
                session,
                default)).Value);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task Deletion_intent_survives_runtime_claim_and_completion_but_rejects_managed_changes()
    {
        var resource = await Seed("PostgresCluster");
        var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>()
            .Single(item => item.Kind == resource.Address.Kind);
        await Services.GetRequiredService<IMongoCollection<TenantQuotaUsage>>()
            .InsertOneAsync(
                QuotaDomainFactory.CreateUsage(Data.TenantId, DateTime.UtcNow) with
                {
                    Values = ImmutableList.Create(
                        new QuotaValue(CpuQuota.QuotaKey, 250),
                        new QuotaValue(RamQuota.QuotaKey, 256)),
                });
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var active = Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(Data.TenantId, resource),
                session,
                default)).Value);
        Assert.IsType<GitLifecycleRemovalRequested>(
            (await provider.RemoveAsync(
                new RemoveLifecycleResourceRequest(authorization.Authority, resource, active.Version),
                session,
                default)).Value);
        await session.CommitTransactionAsync();

        async Task<DeclarationVersionToken> Read()
        {
            session.StartTransaction();
            var current = Assert.IsType<GitLifecycleResourceSnapshot>(
                (await provider.ReadLifecycleAsync(
                    new ReadLifecycleResourceRequest(Data.TenantId, resource),
                    session,
                    default)).Value);
            await session.CommitTransactionAsync();
            Assert.Equal(GitLifecyclePresence.Deleting, current.Presence);
            return current.Version;
        }

        var baseline = await Read();
        var deployment = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == resource.ResourceId)
            .SingleAsync();
        var start = deployment.UpdatedAtUtc.AddSeconds(1);
        var claim = Id();
        var reconciling = deployment.Start(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Delete,
            claim,
            start,
            start.AddMinutes(2));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, reconciling);
        Assert.Equal(baseline.Documents, (await Read()).Documents);
        var completed = reconciling.Complete(
            deployment.DesiredGeneration,
            ResourceDeploymentOperation.Delete,
            claim,
            [],
            start.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, completed);
        Assert.Equal(baseline.Documents, (await Read()).Documents);

        var selectors = completed with
        {
            ResolvedPlacement = completed.ResolvedPlacement with
            {
                Compute = completed.ResolvedPlacement.Compute with
                {
                    NodeSelector = ImmutableList.Create(
                        ResolvedComputeNodeSelector.Create("zone", "one"),
                        ResolvedComputeNodeSelector.Create("pool", "two")),
                },
            },
        };
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, selectors);
        var ordered = await Read();
        var reversed = selectors with
        {
            ResolvedPlacement = selectors.ResolvedPlacement with
            {
                Compute = selectors.ResolvedPlacement.Compute with
                {
                    NodeSelector = selectors.ResolvedPlacement.Compute.NodeSelector.Reverse().ToImmutableList(),
                },
            },
        };
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, reversed);
        Assert.Equal(ordered.Documents, (await Read()).Documents);

        var changes = new[]
        {
            completed with { DesiredGeneration = completed.DesiredGeneration + 1 },
            completed with { ResourceRevision = completed.ResourceRevision + 1 },
            completed with { FixedReplicas = completed.FixedReplicas + 1 },
            completed with
            {
                ResolvedPlacement = completed.ResolvedPlacement with
                {
                    Storage = completed.ResolvedPlacement.Storage! with { StorageClassName = "changed" },
                },
            },
            completed with
            {
                ResolvedPlacement = completed.ResolvedPlacement with
                {
                    Compute = completed.ResolvedPlacement.Compute with { ComputeProfileId = Id() },
                },
            },
        };
        foreach (var changed in changes)
        {
            await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, changed);
            Assert.False(baseline.Documents.SequenceEqual((await Read()).Documents));
        }

        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, completed);
        await Services.GetRequiredService<IMongoCollection<PostgresCluster>>()
            .UpdateOneAsync(
                item => item.Id == resource.ResourceId,
                Builders<PostgresCluster>.Update.Set(item => item.Spec.Storage, 99));
        Assert.False(baseline.Documents.SequenceEqual((await Read()).Documents));
    }

    [Theory]
    [InlineData(GitLifecycleAction.Remove)]
    [InlineData(GitLifecycleAction.Replace)]
    public async Task Lifecycle_warnings_identify_operator_storage_cleanup_and_bootstrap_policy(
        GitLifecycleAction action)
    {
        var resource = await Seed("PostgresCluster");
        var collection = Services.GetRequiredService<IMongoCollection<PostgresCluster>>();
        var before = await collection.Find(item => item.Id == resource.ResourceId).SingleAsync();
        var provider = Assert.IsAssignableFrom<IDeclarativeLifecycleWarningProvider>(
            Services.GetServices<IDeclarativeResourceProvider>().Single(item => item.Kind == "PostgresCluster"));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var request = new ReadLifecycleWarningsRequest(before.TenantId, before.Id, action, []);
        var codes = await provider.ReadLifecycleWarningsAsync(request, session, default);
        Assert.Contains("PostgresOperatorManagesStorageCleanup", codes);
        Assert.Contains("PersistentVolumeReclaimPolicyDeterminesDataRetention", codes);
        Assert.Equal(action == GitLifecycleAction.Replace, codes.Contains("PostgresReplacementRequiresBootstrap"));
        Assert.Equal(action == GitLifecycleAction.Replace ? 3 : 2, codes.Count);
        Assert.Empty(await provider.ReadLifecycleWarningsAsync(request with { TenantId = Id() }, session, default));
        Assert.Empty(await provider.ReadLifecycleWarningsAsync(request with { ResourceId = Id() }, session, default));
        await session.CommitTransactionAsync();
        Assert.Equal(
            before.ToBsonDocument(),
            (await collection.Find(item => item.Id == before.Id).SingleAsync()).ToBsonDocument());
    }

    [Fact]
    public async Task Restore_selects_the_archived_profiles_again_after_they_are_renamed()
    {
        var original = await Seed("PostgresCluster");
        var source = await Services.GetRequiredService<IMongoCollection<PostgresCluster>>()
            .Find(item => item.Id == original.ResourceId)
            .SingleAsync();
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == source.Id).SingleAsync();
        var computes = Services.GetRequiredService<IMongoCollection<ComputeProfile>>();
        var compute = await computes.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        var stores = Services.GetRequiredService<IMongoCollection<StorageProfile>>();
        var storage = await stores.Find(item => item.Id == TestData.DefaultStorageProfileId).SingleAsync();
        var renamedCompute = compute.Reconfigure(
            "Renamed compute",
            compute.Description,
            compute.AllowedResourceTypes.Select(ResourceTypeId.Create),
            compute.TenantAccess,
            compute.TargetMappings,
            compute.IsEnabled,
            compute.IsDefault,
            DateTime.UtcNow);
        var renamedStorage = storage.Reconfigure(
            "Renamed storage",
            storage.Description,
            storage.IsEnabled,
            storage.IsDefault,
            storage.TargetMappings,
            storage.AllowedResourceTypes.Select(ResourceTypeId.Create),
            storage.TenantAccess,
            storage.SizeLimits,
            DateTime.UtcNow);
        await computes.ReplaceOneAsync(item => item.Id == compute.Id, renamedCompute);
        await stores.ReplaceOneAsync(item => item.Id == storage.Id, renamedStorage);
        var targetId = Id();
        var origin = new PostgresRecoveryOrigin(
            Id(),
            Id(),
            "source",
            new PostgresCopyRecoveryTarget("20261012T130001"));
        var configuration = new PostgresCreationConfiguration(
            "restored-after-profile-rename",
            source.ResourceGroupId,
            17,
            1,
            10,
            storage.Id,
            compute.Id,
            new PlacementRequest(placement.IsolationScopeId),
            null);
        RecordRestoreTargetCreation receipt = (
            _, session,
            _) =>
        {
            Assert.True(session.IsInTransaction);
            return Task.FromResult(RestoreTargetCreationDecision.Recorded);
        };

        var result = await Services.GetRequiredService<PostgresClusterCreator>()
            .CreateAsync(
                new PostgresCreationCommand(
                    source.TenantId,
                    targetId,
                    configuration,
                    PostgresCreationAuthority.NewRecovery(
                        origin,
                        new PostgresRestorePlacement(
                            placement.ResolvedPlacement.DeploymentTargetId,
                            placement.RuntimeCellId),
                        receipt)),
                default);

        Assert.IsType<PostgresCreationOutcome.Created>(result);
        var restored = await DbContext.ResourceDeployments.Find(item => item.ResourceId == targetId).SingleAsync();
        Assert.Equal(placement.RuntimeCellId, restored.RuntimeCellId);
        Assert.Equal(renamedCompute.DisplayName, restored.ResolvedPlacement.Compute.DisplayName);
        Assert.Equal(renamedStorage.Id, restored.ResolvedPlacement.Storage!.StorageProfileId);
    }

    [Fact]
    public async Task Restore_rejects_current_disabled_compute_before_creating_target_or_credentials()
    {
        var original = await Seed("PostgresCluster");
        var clusters = Services.GetRequiredService<IMongoCollection<PostgresCluster>>();
        var source = await clusters.Find(item => item.Id == original.ResourceId).SingleAsync();
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == source.Id).SingleAsync();
        var computes = Services.GetRequiredService<IMongoCollection<ComputeProfile>>();
        var compute = await computes.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        await computes.ReplaceOneAsync(
            item => item.Id == compute.Id,
            compute with
            {
                IsEnabled = false, Revision = compute.Revision + 1,
            });
        var secrets = Services.GetRequiredService<IMongoCollection<Secret>>();
        var secretCount = await secrets.CountDocumentsAsync(_ => true);
        var targetId = Id();
        var origin = new PostgresRecoveryOrigin(
            Id(),
            Id(),
            "source",
            new PostgresCopyRecoveryTarget("20261012T130001"));
        var configuration = new PostgresCreationConfiguration(
            "disabled-profile-restore",
            source.ResourceGroupId,
            17,
            1,
            10,
            TestData.DefaultStorageProfileId,
            compute.Id,
            new PlacementRequest(placement.IsolationScopeId),
            null);
        RecordRestoreTargetCreation receipt = (
            _, _,
            _) => throw new InvalidOperationException("Rejected admission must never record a target.");

        var result = await Services.GetRequiredService<PostgresClusterCreator>()
            .CreateAsync(
                new PostgresCreationCommand(
                    source.TenantId,
                    targetId,
                    configuration,
                    PostgresCreationAuthority.NewRecovery(
                        origin,
                        new PostgresRestorePlacement(
                            placement.ResolvedPlacement.DeploymentTargetId,
                            placement.RuntimeCellId),
                        receipt)),
                default);

        var rejected = Assert.IsType<PostgresCreationOutcome.Rejected>(result);
        Assert.IsType<CreatePostgresClusterError.CreateCompute>(rejected.Item);
        Assert.False(await clusters.Find(item => item.Id == targetId).AnyAsync());
        Assert.Equal(secretCount, await secrets.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task A_recorded_restore_cannot_recreate_a_deleted_cluster_or_issue_another_secret()
    {
        var original = await Seed("PostgresCluster");
        var clusters = Services.GetRequiredService<IMongoCollection<PostgresCluster>>();
        var source = await clusters.Find(item => item.Id == original.ResourceId).SingleAsync();
        var secrets = Services.GetRequiredService<IMongoCollection<Secret>>();
        var secretCount = await secrets.CountDocumentsAsync(_ => true);
        var eventCount = await DbContext.OutboxMessages.CountDocumentsAsync(_ => true);
        var targetId = Id();
        var origin = new PostgresRecoveryOrigin(
            Id(),
            Id(),
            "source",
            new PostgresCopyRecoveryTarget("20261012T130001"));
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == source.Id).SingleAsync();
        var configuration = new PostgresCreationConfiguration(
            "restored",
            source.ResourceGroupId,
            17,
            1,
            10,
            TestData.DefaultStorageProfileId,
            TestData.DefaultComputeProfileId,
            new PlacementRequest(placement.IsolationScopeId),
            null);
        var creationAttempts = 0;
        RecordRestoreTargetCreation receipt = async (
            record, session,
            ct) =>
        {
            Assert.Equal(
                new RecordRestoreTargetCreationRequest(source.TenantId, origin.OperationId, origin.ArchiveId, targetId),
                record);
            Assert.True(session.IsInTransaction);
            Assert.True(await clusters.Find(session, item => item.Id == targetId).AnyAsync(ct));
            Assert.True(await secrets.CountDocumentsAsync(session, _ => true, cancellationToken: ct) > secretCount);
            creationAttempts++;
            return RestoreTargetCreationDecision.AlreadyRecorded;
        };

        var outcome = await Services.GetRequiredService<PostgresClusterCreator>()
            .CreateAsync(
                new PostgresCreationCommand(
                    source.TenantId,
                    targetId,
                    configuration,
                    PostgresCreationAuthority.NewRecovery(
                        origin,
                        new PostgresRestorePlacement(
                            placement.ResolvedPlacement.DeploymentTargetId,
                            placement.RuntimeCellId),
                        receipt)),
                default);
        var error = Assert.IsType<PostgresCreationOutcome.Rejected>(outcome).Item;
        var reason = Assert.IsType<CreatePostgresClusterError.CreateState>(error).Item;
        Assert.True(reason.IsPostgresClusterRestoreTargetAlreadyCreated);
        Assert.True(creationAttempts > 0);
        Assert.False(await clusters.Find(item => item.Id == targetId).AnyAsync());
        Assert.Equal(secretCount, await secrets.CountDocumentsAsync(_ => true));
        Assert.Equal(eventCount, await DbContext.OutboxMessages.CountDocumentsAsync(_ => true));
    }

    private async Task<GitLifecycleResourceReference> Seed(string kind)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var target = TestData.SeedDeploymentTarget().AttestForTests() with { TechnicalName = "lab" };
        await Fixture.Database.GetCollection<DeploymentTarget>("DeploymentTargets").InsertOneAsync(target);
        var id = Id();
        var type = ResourceTypeId.Create(kind == "RedisService" ? "pole/redis" : "pole/postgresql");
        var computes = Services.GetRequiredService<IMongoCollection<ComputeProfile>>();
        var profile = await computes.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        await computes.ReplaceOneAsync(
            item => item.Id == profile.Id,
            profile with { AllowedResourceTypes = profile.AllowedResourceTypes.Add(type.Value) });
        var stores = Services.GetRequiredService<IMongoCollection<StorageProfile>>();
        var storage = await stores.Find(item => item.Id == TestData.DefaultStorageProfileId).SingleAsync();
        await stores.ReplaceOneAsync(
            item => item.Id == storage.Id,
            storage with { AllowedResourceTypes = storage.AllowedResourceTypes.Add(type.Value) });
        await Fixture.Database
            .GetCollection<PostgresCluster>("Postgres")
            .InsertOneAsync(
                PostgresCluster.Create(
                    group.TenantId,
                    "lifecycle-workload",
                    group.Id,
                    17,
                    TestData.DefaultStorageProfileId,
                    new CreatePostgresClusterOptions(
                        FSharpOption<string>.Some(id),
                        1,
                        10,
                        PostgresReplicationMode.Asynchronous)));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<RegisteredResource>(
            (await Services.GetRequiredService<IResourceRegistrar>()
                .RegisterAsync(
                    new RegisterResourceRequest(
                        group.TenantId,
                        group.Id,
                        new ResourceRegistrationDescriptor(type, id, "lifecycle-workload")),
                    session)).Value);
        var compute = new ResourceDeploymentComputeConfiguration(
            TestData.DefaultComputeProfileId,
            TestData.DefaultDeploymentTargetId,
            "default",
            new ResourceDeploymentComputeResourceValues(250, 256),
            new ResourceDeploymentComputeResourceValues(1000, 1024),
            ComputeArchitecture.Any,
            [],
            [],
            [],
            [],
            [],
            null);
        Assert.IsType<PlacementSummaryDto>(
            (await Services.GetRequiredService<CreateResourceDeployment>()(
                new CreateResourceDeploymentRequest(
                    Id(),
                    group.TenantId,
                    type,
                    id,
                    group.Id,
                    group.DefaultIsolationScopeId,
                    new ResolvedResourceDeploymentTarget(
                        TestData.DefaultDeploymentTargetId,
                        target.WorkloadConfiguration.Revision,
                        null),
                    compute,
                    new ResourceDeploymentStorageConfiguration(TestData.DefaultStorageProfileId, "standard"),
                    ResourcePlacementCapability.SingleTarget,
                    StorageSizeGb: 10),
                session)).Value);
        await session.CommitTransactionAsync();
        return new GitLifecycleResourceReference(new ResourceAddress(kind, "lifecycle-workload"), id);
    }

    private static string Id() => ObjectId.GenerateNewId().ToString();

    // Isolate the owning feature's transaction boundary; the GitOps suite exercises real admission.
    private sealed class ReviewedAuthority(
        string tenantId
    ) : IGitOpsMutations, IGitLifecyclePlanGuard
    {
        public GitLifecycleMutationEffect ExpectedEffect { get; set; } = GitLifecycleMutationEffect.Remove;
        public Dictionary<ResourceAddress, string> References { get; } = [];
        public HashSet<(string Kind, string Id)> Managed { get; } = [];

        public GitLifecycleAuthority Authority { get; } = new(
            tenantId,
            "source",
            "run",
            1,
            1,
            1,
            "worker",
            1,
            "preview",
            "reviewed");

        public GitLifecycleAuthority? Observed { get; private set; }

        public Task<ReadLifecycleApprovedScopeOutcome> ReadScopeAsync(
            GitLifecycleAuthority authority,
            IClientSessionHandle session,
            CancellationToken ct) => Task.FromResult<ReadLifecycleApprovedScopeOutcome>(
            authority == Authority ? new GitLifecycleApprovedScope([]) : new StaleGitExecution());

        public Task<bool> AuthorizeAsync(
            AuthorizeGitResourceMutationRequest request,
            IClientSessionHandle session,
            CancellationToken ct)
        {
            Observed = request.Lifecycle;
            return Task.FromResult(
                request.Lifecycle is null
                    ? !Managed.Contains((request.Kind, request.ResourceId))
                    : request.Lifecycle == Authority && request.LifecycleEffect == ExpectedEffect);
        }

        public Task<GitOperationResult> ExecuteAsync(
            GitOperation operation,
            Func<IClientSessionHandle, CancellationToken, Task<GitOperationResult>> mutation,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<GitOperationResult?> BeginAsync(
            GitOperation operation,
            IClientSessionHandle session,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<GitOperationResult> CompleteAsync(
            CompleteGitOperationRequest request,
            IClientSessionHandle session,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> ResolveAsync(
            ResolveGitResourceRequest request,
            IClientSessionHandle session,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> ResolveAcceptedAsync(
            ResolveAcceptedGitReferenceRequest request,
            IClientSessionHandle session,
            CancellationToken ct) => Task.FromResult(References.GetValueOrDefault(request.Address));

        public Task<PinGitReferenceOutcome> PinReferenceAsync(PinGitReferenceRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, GitResourceStatus>> StatusesAsync(
            LoadGitResourceStatusesRequest request,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<GitResourceStatus?> StatusAsync(LoadGitResourceStatusRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
