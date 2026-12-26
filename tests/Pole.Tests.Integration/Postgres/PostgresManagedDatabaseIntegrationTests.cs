// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Domain;
using Pole.Testing.Kubernetes;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.Postgres;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class PostgresManagedDatabaseIntegrationTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static string Id() => ObjectId.GenerateNewId().ToString();

    private IMongoCollection<PostgresManagedDatabase> Claims =>
        Services.GetRequiredService<IMongoCollection<PostgresManagedDatabase>>();

    private IMongoCollection<PostgresCluster> Clusters =>
        Services.GetRequiredService<IMongoCollection<PostgresCluster>>();

    [Fact]
    public void Managed_database_provider_contracts_resolve_from_production_composition()
    {
        Assert.NotNull(Services.GetRequiredService<ClaimPostgresManagedDatabase>());
        Assert.NotNull(Services.GetRequiredService<EnsurePostgresManagedDatabase>());
        Assert.NotNull(Services.GetRequiredService<PurgePostgresManagedDatabase>());
    }

    [Fact]
    public async Task Claim_is_cross_group_tenant_scoped_idempotent_and_keeps_private_credentials_at_postgres_owner()
    {
        var host = await SeedHost(PostgresReplicationMode.SynchronousHa);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await StageOwner(
            host.SourceGroup,
            ResourceTypeId.Create(host.Owner.ResourceType),
            host.Owner.ResourceId,
            1,
            session);
        var request = Request(host);
        var first = Assert.IsType<PostgresManagedDatabaseReference>(
            (await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(request, session, default)).Value);
        await session.CommitTransactionAsync();
        var saved = await Claims.Find(item => item.Id == first.ClaimId).SingleAsync();
        Assert.Equal(host.Cluster.Id, saved.ClusterId);
        Assert.Equal(host.SourceGroup.Id, saved.Source.ResourceGroupId);
        Assert.NotEqual(host.Group.Id, saved.Source.ResourceGroupId);
        Assert.Equal(host.Placement.Id, saved.Target.DeploymentId);
        var credential = await Services.GetRequiredService<IMongoCollection<Secret>>()
            .Find(item => item.Id == saved.CredentialId)
            .SingleAsync();
        Assert.Equal(host.Group.Id, credential.ResourceGroupId);
        Assert.Equal(host.Group.DefaultIsolationScopeId, credential.IsolationScopeId);
        var management = Assert.IsType<ProviderManagedSecret>(credential.Management);
        Assert.Equal(host.Cluster.Id, management.ResourceId);
        Assert.Equal($"database:{saved.Id}", management.Purpose);
        Assert.Equal(ManagedSecretSharing.OwnerOnly, management.Sharing);
        Assert.False(credential.AllowsSharing);
        Assert.Equal(1, (await Clusters.Find(item => item.Id == host.Cluster.Id).SingleAsync()).PlanningFence);
        Assert.IsType<SecretReferenceRejected>(
            (await Services.GetRequiredService<PersistSecretBinding>()(
                host.Group.TenantId,
                credential.Id,
                SecretBinding.Create(
                    Id(),
                    host.Owner.ResourceType,
                    host.Owner.ResourceId,
                    new AllSecretDeployments(),
                    []),
                Data.Actor,
                default)).Value);
        session.StartTransaction();
        var repeated = Assert.IsType<PostgresManagedDatabaseReference>(
            (await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(request, session, default)).Value);
        Assert.Equal(first, repeated);
        await session.CommitTransactionAsync();
        Assert.Equal(1, await Claims.CountDocumentsAsync(item => item.ClusterId == host.Cluster.Id));
        Assert.Equal(1, (await Clusters.Find(item => item.Id == host.Cluster.Id).SingleAsync()).PlanningFence);
        var unavailable = await Services.GetRequiredService<EnsurePostgresManagedDatabase>()(
            new EnsurePostgresManagedDatabaseRequest(Id(), host.Owner),
            default);
        Assert.IsType<PostgresManagedDatabaseUnavailable>(unavailable.Value);
    }

    [Fact]
    public async Task Aborted_consumer_create_rolls_back_claim_private_secret_registration_deployment_and_outbox()
    {
        var host = await SeedHost(PostgresReplicationMode.SynchronousHa);
        var before = await DbContext.CountOutboxMessagesAsync(host.Group.TenantId, "pole.secrets/v1/secret-changed");
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var source = await StageOwner(
            host.SourceGroup,
            ResourceTypeId.Create(host.Owner.ResourceType),
            host.Owner.ResourceId,
            1,
            session);
        var reference = Assert.IsType<PostgresManagedDatabaseReference>(
            (await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(Request(host), session, default)).Value);
        var staged = await Claims.Find(session, item => item.Id == reference.ClaimId).SingleAsync();
        await session.AbortTransactionAsync();
        Assert.Equal(0, await Claims.CountDocumentsAsync(item => item.Id == reference.ClaimId));
        Assert.Equal(
            0,
            await Services.GetRequiredService<IMongoCollection<Secret>>()
                .CountDocumentsAsync(item => item.Id == staged.CredentialId));
        Assert.Equal(
            0,
            await Services.GetRequiredService<IMongoCollection<SecretVersion>>()
                .CountDocumentsAsync(item => item.SecretId == staged.CredentialId));
        Assert.Equal(0, await DbContext.ResourceDeployments.CountDocumentsAsync(item => item.Id == source.Id));
        Assert.Null(
            await Services.GetRequiredService<LoadRegisteredResource>()(
                new LoadRegisteredResourceRequest(
                    host.Group.TenantId,
                    ResourceTypeId.Create(host.Owner.ResourceType),
                    host.Owner.ResourceId),
                default));
        Assert.Equal(0, (await Clusters.Find(item => item.Id == host.Cluster.Id).SingleAsync()).PlanningFence);
        Assert.Equal(
            before,
            await DbContext.CountOutboxMessagesAsync(host.Group.TenantId, "pole.secrets/v1/secret-changed"));
    }

    [Fact]
    public async Task Three_asynchronous_replicas_are_ineligible_and_wrong_tenant_cannot_claim()
    {
        var host = await SeedHost(PostgresReplicationMode.Asynchronous);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await StageOwner(
            host.SourceGroup,
            ResourceTypeId.Create(host.Owner.ResourceType),
            host.Owner.ResourceId,
            1,
            session);
        var claim = Services.GetRequiredService<ClaimPostgresManagedDatabase>();
        var rejected
            = Assert.IsType<PostgresManagedDatabaseIneligible>((await claim(Request(host), session, default)).Value);
        Assert.Equal(PostgresManagedDatabaseIneligibility.SynchronousHaRequired, rejected.Reason);
        var wrongTenant = Request(host) with { TenantId = Id() };
        Assert.IsType<PostgresManagedDatabaseUnavailable>((await claim(wrongTenant, session, default)).Value);
        await session.AbortTransactionAsync();
        Assert.Equal(0, await Claims.CountDocumentsAsync(item => item.ClusterId == host.Cluster.Id));
    }

    [Fact]
    public async Task Claim_rejects_a_consumer_request_for_another_target()
    {
        var host = await SeedHost(PostgresReplicationMode.SynchronousHa);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await StageOwner(
            host.SourceGroup,
            ResourceTypeId.Create(host.Owner.ResourceType),
            host.Owner.ResourceId,
            1,
            session);
        var request = Request(host);
        request = request with { Placement = request.Placement with { DeploymentTargetId = Id() } };
        var result = await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(request, session, default);
        Assert.Equal(
            PostgresManagedDatabaseIneligibility.DeploymentTargetMismatch,
            Assert.IsType<PostgresManagedDatabaseIneligible>(result.Value).Reason);
        await session.AbortTransactionAsync();
        Assert.Equal(0, await Claims.CountDocumentsAsync(item => item.ClusterId == host.Cluster.Id));
    }

    [Fact]
    public async Task Live_claim_blocks_shared_update_and_deletion_boundaries_until_private_credential_purge()
    {
        var host = await SeedHost(PostgresReplicationMode.SynchronousHa);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await StageOwner(
            host.SourceGroup,
            ResourceTypeId.Create(host.Owner.ResourceType),
            host.Owner.ResourceId,
            1,
            session);
        var reference = Assert.IsType<PostgresManagedDatabaseReference>(
            (await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(Request(host), session, default)).Value);
        await session.CommitTransactionAsync();
        var current = await Clusters.Find(item => item.Id == host.Cluster.Id).SingleAsync();
        session.StartTransaction();
        var unsafeUpdate = await Services.GetRequiredService<PersistUpdatedPostgresCluster>()(
            new PersistUpdatedPostgresClusterRequest(
                current,
                current.UpdateDesiredState(3, 10, PostgresReplicationMode.Asynchronous),
                null),
            session,
            default);
        var updateError
            = Assert.IsType<PostgresOutcome<Unit, PostgresClusterUpdateConflict>.PostgresError>(unsafeUpdate);
        Assert.Equal(PostgresMutationConflictReason.ManagedDatabaseDependency, updateError.Item.Reason);
        await session.AbortTransactionAsync();
        session.StartTransaction();
        var deleting = await Services.GetRequiredService<BeginPostgresClusterDeletion>()(
            new BeginPostgresClusterDeletionRequest(current, current.BeginDeletion(DateTime.UtcNow), null, null),
            session,
            default);
        var deletionError
            = Assert.IsType<PostgresOutcome<Unit, PostgresClusterDeletionConflict>.PostgresError>(deleting);
        Assert.Equal(PostgresMutationConflictReason.ManagedDatabaseDependency, deletionError.Item.Reason);
        await session.AbortTransactionAsync();
        var store = Services.GetRequiredService<PostgresManagedDatabaseStateStore>();
        var purging = (await store.BeginPurgeAsync(host.Group.TenantId, host.Owner, default)).Value;
        Assert.IsType<PurgingPostgresManagedDatabase>(purging.State);
        Assert.True(await store.CompletePurgeAsync(purging, default));
        var tombstone = await Claims.Find(item => item.Id == reference.ClaimId).SingleAsync();
        Assert.IsType<PurgedPostgresManagedDatabase>(tombstone.State);
        Assert.Equal(
            0,
            await Services.GetRequiredService<IMongoCollection<Secret>>()
                .CountDocumentsAsync(item => item.Id == purging.CredentialId));
        Assert.Equal(
            0,
            await Services.GetRequiredService<IMongoCollection<SecretVersion>>()
                .CountDocumentsAsync(item => item.SecretId == purging.CredentialId));
        current = await Clusters.Find(item => item.Id == host.Cluster.Id).SingleAsync();
        session.StartTransaction();
        var allowed = await Services.GetRequiredService<BeginPostgresClusterDeletion>()(
            new BeginPostgresClusterDeletionRequest(current, current.BeginDeletion(DateTime.UtcNow), null, null),
            session,
            default);
        Assert.IsType<PostgresOutcome<Unit, PostgresClusterDeletionConflict>.PostgresSuccess>(allowed);
        await session.AbortTransactionAsync();
        session.StartTransaction();
        Assert.IsType<PostgresManagedDatabaseChanged>(
            (await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(Request(host), session, default)).Value);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task Purge_closes_access_before_dropping_the_database_then_the_role_and_releases_the_credential_last()
    {
        var host = await SeedHost(PostgresReplicationMode.SynchronousHa);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await StageOwner(
            host.SourceGroup,
            ResourceTypeId.Create(host.Owner.ResourceType),
            host.Owner.ResourceId,
            1,
            session);
        var reference = Assert.IsType<PostgresManagedDatabaseReference>(
            (await Services.GetRequiredService<ClaimPostgresManagedDatabase>()(Request(host), session, default)).Value);
        await session.CommitTransactionAsync();
        var claim = await Claims.Find(item => item.Id == reference.ClaimId).SingleAsync();
        var ns = claim.Target.KubernetesNamespace;
        var api = new FakeKubernetesApi().AddNamespace(ns)
            .RegisterCustomResource("postgresql.cnpg.io", "v1", "databases", "Database")
            .RegisterCustomResource("postgresql.cnpg.io", "v1", "databaseroles", "DatabaseRole");
        api.Seed(PostgresManagedDatabaseManifests.networkPolicy(claim, []));
        api.Seed(PostgresManagedDatabaseProbeManifests.policy(claim));
        var sourceEgress = PostgresManagedDatabaseManifests.networkPolicy(claim, []);
        sourceEgress.Metadata.Name = PostgresManagedDatabaseManifests.egressPolicyName(claim);
        sourceEgress.Metadata.NamespaceProperty = "source-cell";
        api.AddNamespace("source-cell").Seed(sourceEgress);
        api.Seed(
            new V1Job
            {
                Metadata = new V1ObjectMeta
                {
                    Name = PostgresManagedDatabaseProbeManifests.name(claim),
                    NamespaceProperty = ns,
                    Labels = PostgresManagedDatabaseManifests.labels(claim).ToDictionary(),
                },
                Spec = new V1JobSpec
                {
                    Template = new V1PodTemplateSpec
                    {
                        Spec = new V1PodSpec
                        {
                            RestartPolicy = "Never",
                            Containers = [new V1Container { Name = "verify", Image = "postgres" }],
                        },
                    },
                },
            });
        foreach (var native in new object[]
                 {
                     PostgresManagedDatabaseManifests.database(claim, "cluster-uid"),
                     PostgresManagedDatabaseManifests.role(claim, "managed-login", "cluster-uid"),
                 })
        {
            var item = JsonSerializer.SerializeToNode(native)!.AsObject();
            item["metadata"]!["finalizers"] = new JsonArray("cnpg.io/reclaim");
            api.Seed(item);
        }

        using var clients = new FakeKubernetesClientProvider();
        clients.Add(claim.Target.DeploymentTargetId, api);
        var purge = new PurgeOwnedPostgresManagedDatabase(
            Services.GetRequiredService<PostgresManagedDatabaseStateStore>(),
            clients,
            Services.GetRequiredService<PostgresManagedDatabaseNative>(),
            Services.GetRequiredService<PostgresManagedDatabaseProbe>(),
            Services.GetRequiredService<LoadResourceDeploymentRuntimePlacements>());
        var request = new PurgePostgresManagedDatabaseRequest(claim.TenantId, host.Owner);
        var secrets = Services.GetRequiredService<IMongoCollection<Secret>>();
        bool Deleting(string plural) => api.Requests.Any(item => item.Is("delete", plural));

        async Task ExpectPendingAsync(PostgresManagedDatabasePendingReason reason) => Assert.Equal(
            reason,
            Assert.IsType<PostgresManagedDatabasePending>((await purge.InvokeAsync(request, default)).Value).Reason);

        clients.Fail(
            claim.Target.DeploymentTargetId,
            new DeploymentTargetUnavailableException(
                claim.Target.DeploymentTargetId,
                DeploymentTargetUnavailableReason.NotFound));
        await ExpectPendingAsync(PostgresManagedDatabasePendingReason.PlacementUnavailable);
        Assert.False((await Claims.Find(item => item.Id == claim.Id).SingleAsync()).IsActive);
        Assert.Empty(api.Requests);

        // Access closes first: the probe job and both network policies must be gone before any native deletion.
        clients.Recover(claim.Target.DeploymentTargetId);
        var probeAccess = PostgresManagedDatabaseProbeManifests.policyName(claim);
        api.Fail(item => item.Is("delete", "networkpolicies", probeAccess), HttpStatusCode.Conflict, times: 2);
        await ExpectPendingAsync(PostgresManagedDatabasePendingReason.PurgePending);
        Assert.True(
            api.Requests.Any(item => item.Is("delete", "jobs", PostgresManagedDatabaseProbeManifests.name(claim))));
        await ExpectPendingAsync(PostgresManagedDatabasePendingReason.PurgePending);
        Assert.Empty(api.List<V1Job>(ns));
        Assert.False(Deleting("databases"));
        await ExpectPendingAsync(PostgresManagedDatabasePendingReason.PurgePending);
        Assert.Empty(api.List<V1NetworkPolicy>());
        Assert.True(Deleting("databases"));
        Assert.False(Deleting("databaseroles"));

        await ExpectPendingAsync(PostgresManagedDatabasePendingReason.PurgePending);
        Assert.Single(api.Requests, item => item.Is("delete", "databases"));
        Assert.False(Deleting("databaseroles"));

        api.Modify(
            "postgresql.cnpg.io/v1",
            "databases",
            ns,
            PostgresManagedDatabaseManifests.resourceName(claim),
            item => item["metadata"]!["finalizers"] = new JsonArray());
        await ExpectPendingAsync(PostgresManagedDatabasePendingReason.PurgePending);
        Assert.True(Deleting("databaseroles"));
        Assert.Equal(1, await secrets.CountDocumentsAsync(item => item.Id == claim.CredentialId));

        api.Modify(
            "postgresql.cnpg.io/v1",
            "databaseroles",
            ns,
            PostgresManagedDatabaseManifests.resourceName(claim),
            item => item["metadata"]!["finalizers"] = new JsonArray());
        Assert.IsType<PostgresManagedDatabasePurged>((await purge.InvokeAsync(request, default)).Value);
        Assert.True((await Claims.Find(item => item.Id == claim.Id).SingleAsync()).IsPurged);
        Assert.Equal(0, await secrets.CountDocumentsAsync(item => item.Id == claim.CredentialId));
        Assert.IsType<PostgresManagedDatabasePurged>((await purge.InvokeAsync(request, default)).Value);
    }

    [Fact]
    public async Task Candidates_are_the_tenants_applied_synchronous_HA_clusters_on_the_requested_target()
    {
        var eligible = await SeedHost(PostgresReplicationMode.SynchronousHa, "eligible");
        await Apply(eligible.Placement);
        await SeedHost(PostgresReplicationMode.SynchronousHa, "still-applying");
        await Apply((await SeedHost(PostgresReplicationMode.Asynchronous, "asynchronous")).Placement);
        var read = Services.GetRequiredService<ReadPostgresManagedDatabaseCandidates>();

        var all = TenantReadScope.AllGroups(eligible.Group.TenantId);
        var candidate = Assert.Single(await read.Invoke(all, TestData.DefaultDeploymentTargetId, default));

        Assert.Equal(
            new PostgresManagedDatabaseCandidate(
                eligible.Cluster.Id,
                "eligible",
                TestData.DefaultDeploymentTargetId,
                eligible.Group.Id,
                eligible.Group.DefaultIsolationScopeId,
                3,
                nameof(PostgresReplicationMode.SynchronousHa)),
            candidate);
        Assert.Empty(await read.Invoke(all, Id(), default));
        Assert.Empty(await read.Invoke(TenantReadScope.AllGroups(Id()), TestData.DefaultDeploymentTargetId, default));

        // Candidates follow the read scope: a cluster in a group outside it is not offered.
        Assert.Empty(
            await read.Invoke(
                TenantReadScope.SelectedGroups(eligible.Group.TenantId, [Id()]),
                TestData.DefaultDeploymentTargetId,
                default));
        Assert.Single(
            await read.Invoke(
                TenantReadScope.SelectedGroups(eligible.Group.TenantId, [eligible.Group.Id]),
                TestData.DefaultDeploymentTargetId,
                default));

        // A configuration change the placement has not applied yet makes the cluster ineligible.
        await Clusters.UpdateOneAsync(
            item => item.Id == eligible.Cluster.Id,
            Builders<PostgresCluster>.Update.Inc(item => item.Revision, 1L));
        Assert.Empty(await read.Invoke(all, TestData.DefaultDeploymentTargetId, default));
    }

    private async Task<Host> SeedHost(PostgresReplicationMode mode, string name = "metadata-host")
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup($"{name}-pg"));
        var source = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup($"{name}-app"));
        var cluster = PostgresCluster.Create(
            group.TenantId,
            name,
            group.Id,
            17,
            TestData.DefaultStorageProfileId,
            new CreatePostgresClusterOptions(FSharpOption<string>.Some(Id()), 3, 10, mode));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await Clusters.InsertOneAsync(session, cluster);
        var placement = await StageOwner(group, PostgresResourceDeployment.ResourceType, cluster.Id, 3, session);
        await session.CommitTransactionAsync();
        return new Host(group, source, cluster, new PostgresManagedDatabaseOwner("pole/web-service", Id()), placement);
    }

    private async Task Apply(ResourceDeployment placement)
    {
        var at = placement.UpdatedAtUtc.AddSeconds(1);
        var claim = Id();
        var completed = placement
            .Start(placement.DesiredGeneration, ResourceDeploymentOperation.Apply, claim, at, at.AddMinutes(1))
            .Complete(placement.DesiredGeneration, ResourceDeploymentOperation.Apply, claim, [], at.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == placement.Id, completed);
    }

    private static ClaimPostgresManagedDatabaseRequest Request(Host host) => new(
        host.Group.TenantId,
        host.Cluster.Id,
        host.Owner,
        new PostgresManagedDatabasePlacement(
            host.SourceGroup.Id,
            host.SourceGroup.DefaultIsolationScopeId,
            TestData.DefaultDeploymentTargetId),
        "filer");

    private async Task<ResourceDeployment> StageOwner(
        ResourceGroup group,
        ResourceTypeId type,
        string id,
        int replicas,
        IClientSessionHandle session)
    {
        Assert.IsType<RegisteredResource>(
            (await Services.GetRequiredService<IResourceRegistrar>()
                .RegisterAsync(
                    new RegisterResourceRequest(
                        group.TenantId,
                        group.Id,
                        new ResourceRegistrationDescriptor(type, id, "managed-owner")),
                    session)).Value);
        var now = DateTime.UtcNow;
        var resolved = ResolvedResourcePlacement.Create(
            Id(),
            TestData.DefaultDeploymentTargetId,
            $"managed-{group.Id}",
            1,
            1,
            ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
            null,
            ResourceDeploymentTestData.Compute(),
            now);
        var deployment = ResourceDeploymentFactory.Create(
            group.TenantId,
            type,
            id,
            group.Id,
            group.DefaultIsolationScopeId,
            resolved,
            ResourcePlacementCapability.SingleTarget,
            true,
            ResourceDeploymentFactory.DefaultOptions with { FixedReplicas = replicas });
        await DbContext.ResourceDeployments.InsertOneAsync(session, deployment);
        return deployment;
    }

    private sealed record Host(
        ResourceGroup Group,
        ResourceGroup SourceGroup,
        PostgresCluster Cluster,
        PostgresManagedDatabaseOwner Owner,
        ResourceDeployment Placement
    );
}
