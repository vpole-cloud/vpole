// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Outbox.Domain;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Declarations;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.Postgres.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.Postgres;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A user and a declaration create, change and delete a cluster in the same way.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class PostgresCommandTests(
    MongoReplicaSetFixture fixture
) : PostgresCommandTestBase(fixture)
{
    [Fact]
    public async Task Creation_ends_in_the_same_state()
    {
        await PrepareAsync();
        await ApplyDeclarationAsync();
        var usage = await UsageAsync();

        await CreateAsync();

        await ForgetStartAsync();
        await AssertSameStateAsync();
        Assert.Equal(Twice(usage), await UsageAsync());
    }

    [Fact]
    public async Task Changed_capacity_and_compute_end_in_the_same_state()
    {
        await PrepareAsync();
        await AddLargeProfileAsync();
        await ApplyDeclarationAsync();
        var created = await CreateAsync();

        await ApplyDeclarationAsync(Declaration(instances: 2, size: 6, compute: "large"));
        Saved(
            await SendAsync(
                Change(
                    instances: 2,
                    storage: 6,
                    compute: "large",
                    expected: new ResourceVersion(created.Id, created.Revision))));

        await ForgetStartAsync();
        await AssertSameStateAsync();
        var changed = await ClusterAsync(Requested);
        Assert.Equal((2, 6), (changed.Spec.Instances, changed.Spec.Storage));
        Assert.Equal(created.Revision + 1, changed.Revision);
        Assert.Equal(900, (await PlacementAsync(Requested)).ResolvedPlacement.Compute.Requests.CpuMillis);
        Assert.Equal(["pole/postgresql.created", "pole/postgresql.updated"], await HistoryAsync(changed.Id));
    }

    [Fact]
    public async Task The_same_values_of_a_user_change_nothing()
    {
        await PrepareAsync();
        var created = await CreateAsync();
        var before = await CountsAsync();

        Saved(await SendAsync(Change()));
        Saved(await SendAsync(Change(1, 4, PostgresReplicationMode.Asynchronous, "small")));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(created.Revision, (await ClusterAsync(Requested)).Revision);
    }

    [Fact]
    public async Task A_change_that_the_cluster_cannot_take_is_refused()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        var before = await CountsAsync();
        var usage = await UsageAsync();

        Assert.Equal(
            PostgresCommandError.NewStorageShrinkUnsupported(cluster.Id),
            Refused(await SendAsync(Change(storage: 3))));
        Assert.Equal(
            PostgresCommandError.NewSynchronousHaRequired(cluster.Id),
            Refused(await SendAsync(Change(instances: 2, mode: PostgresReplicationMode.SynchronousHa))));
        Assert.Equal(
            PostgresCommandError.NewReferenceUnavailable(PostgresReference.ComputeProfile, "missing"),
            Refused(await SendAsync(Change(compute: "missing"))));
        var stale = new ResourceVersion(cluster.Id, cluster.Revision - 1);
        Assert.Equal(
            PostgresCommandError.NewRevisionChanged(cluster.Id),
            Refused(await SendAsync(Change(instances: 2, expected: stale))));
        Assert.Equal(
            PostgresCommandError.NewRevisionChanged(cluster.Id),
            Refused(await SendAsync(Deletion(expected: stale))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
    }

    [Fact]
    public async Task Git_does_not_make_a_disk_smaller()
    {
        await PrepareAsync();
        await ApplyDeclarationAsync();
        var cluster = await ClusterAsync(Declared);
        var usage = await UsageAsync();

        await AssertBlockedAsync(await Apply(Declaration(size: 3), commit: "smaller"), "StorageShrinkUnsupported");

        var unchanged = await ClusterAsync(Declared);
        Assert.Equal((cluster.Spec, cluster.Revision), (unchanged.Spec, unchanged.Revision));
        Assert.Equal(usage, await UsageAsync());
    }

    /// <summary>Also with the values that the cluster already has: a user must not learn that Git agrees.</summary>
    [Fact]
    public async Task A_user_does_not_change_or_delete_a_cluster_of_Git()
    {
        await PrepareAsync();
        await ApplyDeclarationAsync();
        var cluster = await ClusterAsync(Declared);
        var before = await CountsAsync();
        var owned = PostgresCommandError.NewConflict(cluster.Id, PostgresMutationConflictReason.GitOwnedConfiguration);

        Assert.Equal(owned, Refused(await SendAsync(Change(name: Declared))));
        Assert.Equal(owned, Refused(await SendAsync(Change(instances: 2, name: Declared))));
        Assert.Equal(owned, Refused(await SendAsync(Deletion(name: Declared))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(cluster.Revision, (await ClusterAsync(Declared)).Revision);
    }

    /// <summary>
    ///     Git removes a declared connection by an operation of its own and waits for its cleanup; a user removes it with
    ///     the cluster.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deletion_ends_in_the_same_state_and_can_be_repeated(bool connected)
    {
        await PrepareAsync();
        await ApplyDeclarationAsync(connected ? [.. Declaration(), DeclaredConnection()] : null);
        var cluster = await CreateAsync();
        if (connected)
            await ConnectAsync("manual");

        var run = await RemoveFromRepositoryAsync(Groups());
        if (connected)
        {
            await CleanUpConnectionsAsync(Declared);
            await ResumeConnectionLifecycleAsync(run);
        }

        Saved(await SendAsync(Deletion(connected ? await ConfirmationAsync(cluster) : null)));
        // The run also removed the connection that the repository declared. The other one waits for a restore.
        var connections = await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync();
        Assert.Equal(connected ? ["manual"] : [], connections.Select(item => item.Name));
        Assert.All(connections, item => Assert.IsType<SuspendedResourceConnection>(item.Lifecycle));

        var (declared, requested) = (await ClusterAsync(Declared), await ClusterAsync(Requested));
        Assert.All(
            new[] { declared, requested },
            cluster => Assert.IsType<DeletingPostgresClusterLifecycle>(cluster.Lifecycle));
        Assert.Equal(declared.Revision, requested.Revision);
        Assert.Equal(declared.Spec, requested.Spec);
        Assert.Equal(ResourceDeploymentOperation.Apply, (await PlacementAsync(Declared)).DesiredOperation);
        Assert.Equal(ResourceDeploymentOperation.Apply, (await PlacementAsync(Requested)).DesiredOperation);
        await ForgetStartAsync();
        Assert.Equal(await HistoryAsync(declared.Id), await HistoryAsync(requested.Id));
        // Both clusters keep their volumes until their erasure.
        var volumes = new[] { declared, requested }.Sum(cluster => cluster.Spec.Instances * cluster.Spec.Storage);
        Assert.All(
            await UsageAsync(),
            item => Assert.Equal(item.Key == StorageQuota.QuotaKey.Value ? volumes : 0, item.Value));

        var before = await CountsAsync();
        Saved(await SendAsync(Deletion()));
        Assert.Equal(before, await CountsAsync());
        Assert.Equal(
            PostgresCommandError.NewClusterDeleting(requested.Id),
            Refused(await SendAsync(Change(instances: 2))));
    }

    [Fact]
    public async Task A_user_deletes_only_the_connections_that_they_confirmed()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        await ConnectAsync("first");
        var first = await ConfirmationAsync(cluster);
        await ConnectAsync("second");
        var both = await ConfirmationAsync(cluster);
        var before = await CountsAsync();
        var usage = await UsageAsync();

        foreach (var outdated in new[] { null, first, "invented" })
            Assert.Equal(
                PostgresCommandError.NewConnectionsNotConfirmed(cluster.Id),
                Refused(await SendAsync(Deletion(outdated))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        Assert.IsType<ActivePostgresClusterLifecycle>((await ClusterAsync(Requested)).Lifecycle);
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
        Saved(await SendAsync(Deletion(both)));
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<SuspendedResourceConnection>(item.Lifecycle));
    }

    /// <summary>Both ends of this connection are the deleted cluster, so one restore has to bring back both.</summary>
    [Fact]
    public async Task A_restore_opens_the_connections_again_and_an_erasure_deletes_them()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        await ConnectAsync("first");
        var original = await ConnectionAsync();

        Saved(await SendAsync(Deletion(await ConfirmationAsync(cluster))));
        var deadline = Assert.IsType<DeletingPostgresClusterLifecycle>((await ClusterAsync(Requested)).Lifecycle)
            .DeletionDeadlineUtc;
        var suspended = Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.Equal(
            (deadline, deadline),
            (suspended.SourceRestorableUntilUtc, suspended.DestinationRestorableUntilUtc));

        var restored = Saved(await SendAsync(new RestorePostgres(Data.TenantId, Requested, null)));
        Assert.Equal(
            (0, 0),
            (restored.LostConnections.Value.Visible.Count, restored.LostConnections.Value.HiddenCount));
        var opened = await ConnectionAsync();
        Assert.Equal(original.Id, opened.Id);
        Assert.Equal(
            Assert.IsType<ActiveResourceConnection>(original.Lifecycle).Target.Snapshot,
            Assert.IsType<ActiveResourceConnection>(opened.Lifecycle).Target.Snapshot);

        Saved(await SendAsync(Deletion(await ConfirmationAsync(cluster))));
        await EraseAsync();
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    /// <summary>The lists of a group read from the registration that a resource is deleted.</summary>
    [Fact]
    public async Task A_deleted_cluster_has_its_deadline_in_the_group_until_it_is_restored()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        Assert.Null(await KeptUntilAsync());

        Saved(await SendAsync(Deletion()));
        Assert.Equal(await DeadlineAsync(), await KeptUntilAsync());

        // The deletion gave the memory back, so the restore needs it again.
        var quotas = Fixture.Database.GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies");
        await quotas.InsertOneAsync(
            QuotaDomainFactory.CreatePolicy(
                Data.TenantId,
                QuotaDelta.Create([new QuotaValue(RamQuota.QuotaKey, 1)]),
                DateTime.UtcNow));
        Assert.True(Refused(await SendAsync(new RestorePostgres(Data.TenantId, Requested, null))).IsQuota);
        Assert.Equal(await DeadlineAsync(), await KeptUntilAsync());

        await quotas.DeleteManyAsync(FilterDefinition<TenantQuotaPolicy>.Empty);
        Saved(await SendAsync(new RestorePostgres(Data.TenantId, Requested, null)));
        Assert.Null(await KeptUntilAsync());

        Saved(await SendAsync(Deletion()));
        Saved(await SendAsync(new ErasePostgres(Data.TenantId, Requested, null)));
        Assert.Equal(await DeadlineAsync(), await KeptUntilAsync());
        Assert.True(await KeptUntilAsync() <= DateTime.UtcNow);

        async Task<DateTime?> KeptUntilAsync() =>
            (await DbContext.ResourceRegistrations.Find(item => item.ResourceId == cluster.Id).SingleAsync())
            .KeptUntilUtc;

        async Task<DateTime> DeadlineAsync() => Assert
            .IsType<DeletingPostgresClusterLifecycle>((await ClusterAsync(Requested)).Lifecycle)
            .DeletionDeadlineUtc;
    }

    /// <summary>A deleted cluster keeps its name, so Git must not take it for a name that is free.</summary>
    [Fact]
    public async Task Git_does_not_create_a_cluster_with_the_name_of_a_deleted_one()
    {
        await PrepareAsync();
        var cluster = await CreateAsync(Declared);
        Saved(await SendAsync(Deletion(name: Declared)));
        var deleted = await ClusterAsync(Declared);
        Assert.IsType<DeletingPostgresClusterLifecycle>(deleted.Lifecycle);

        var plan = await PlanAsync(new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain), Declaration());
        var rejected = Assert.IsType<GitPreviewRejected>(plan);
        Assert.Equal(new GitResourceIdentity("PostgresCluster", Declared, cluster.Id), rejected.Resource);
        Assert.Contains(
            nameof(PostgresDeclarationError.ResourceDeleting),
            Describe(rejected),
            StringComparison.Ordinal);
        await AssertBlockedAsync(await Apply(Declaration()), nameof(PostgresDeclarationError.ResourceDeleting));

        Assert.Equal(
            deleted.Revision,
            (await PostgresResources.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Revision);
        Saved(await SendAsync(new RestorePostgres(Data.TenantId, Declared, null)));
    }

    /// <summary>A deleted cluster keeps its placement, so only its owner can say that nothing may start at it.</summary>
    [Fact]
    public async Task A_deleted_cluster_starts_no_new_connection_and_an_open_one_does_not_stop_its_erasure()
    {
        await PrepareAsync();
        await ApplyDeclarationAsync();
        var cluster = await CreateAsync();
        await ConnectAsync("first", Declared);
        var open = await ConnectionAsync();
        Saved(await SendAsync(Deletion(await ConfirmationAsync(cluster))));

        Assert.IsType<ConnectionPlacementDeleting>(
            Assert.IsType<ResourceConnectionCommandError>(
                    (await Services.SendAsUserAsync(
                        Data,
                        new CreateResourceConnection(
                            Data.TenantId,
                            "late",
                            new ResourceReference("PostgresCluster", Requested),
                            new ResourceReference("PostgresCluster", Declared),
                            "postgres"))).Value)
                .Value);

        await Connections.ReplaceOneAsync(item => item.Id == open.Id, open);
        await EraseAsync();
        Assert.IsType<PurgingPostgresClusterLifecycle>((await ClusterAsync(Requested)).Lifecycle);
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    private Task<ResourceConnection> ConnectionAsync() =>
        Connections.Find(FilterDefinition<ResourceConnection>.Empty).SingleAsync();

    private async Task EraseAsync()
    {
        Saved(await SendAsync(new ErasePostgres(Data.TenantId, Requested, null)));
        using var scope = Services.CreateScope();
        await ActivatorUtilities.CreateInstance<PostgresRetentionJob>(scope.ServiceProvider)
            .ProcessAsync(CancellationToken.None);
    }

    /// <summary>The whole way from the deletion to the event that Backups receives. The copies stay.</summary>
    [Fact]
    public async Task A_deleted_cluster_stops_its_backup_policy_and_keeps_the_archive()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        await CreateBackupsAsync();
        Saved(await SendAsync(Deletion()));
        Assert.IsType<ActiveBackupPolicy>((await PolicyAsync()).Lifecycle);

        await EraseAsync();
        Assert.IsType<ActiveBackupPolicy>((await PolicyAsync()).Lifecycle);
        await FinishDeletionAsync(cluster);
        var message = Assert.Single(
            await DbContext.OutboxMessages.Find(FilterDefinition<OutboxMessage>.Empty).ToListAsync(),
            item => item.EventType.EndsWith("resource-unregistered", StringComparison.Ordinal) &&
                item.PayloadJson.Contains(cluster.Id, StringComparison.Ordinal));
        await Services.GetRequiredService<BackupSourceLifecycle>()
            .RetireAsync(
                new ResourceUnregisteredEvent(
                    cluster.ResourceGroupId,
                    PostgresResourceDeployment.ResourceType.Value,
                    cluster.Id) { EventCore = EventCore.Create(message.TenantId!) },
                default);

        var policy = await PolicyAsync();
        Assert.IsType<StoppingBackupPolicy>(policy.Lifecycle);
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<BackupArchive>("BackupArchives")
                .CountDocumentsAsync(item => item.PolicyId == policy.Id));
    }

    [Fact]
    public async Task A_cluster_with_a_managed_database_is_not_deleted()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        Saved(await SendAsync(Change(instances: 3, mode: PostgresReplicationMode.SynchronousHa)));
        var owner = await ManagedDatabaseClaim.CreateAsync(Services, Fixture, Data, cluster.Id);
        var needed = PostgresCommandError.NewConflict(
            cluster.Id,
            PostgresMutationConflictReason.ManagedDatabaseDependency);
        var before = await CountsAsync();
        var usage = await UsageAsync();

        var kept = Owners(Refused(await SendAsync(Deletion())));
        Assert.Equal((owner, "consumer"), (Assert.Single(kept.Visible).ResourceId, kept.Visible[0].Name));
        Assert.Equal(0, kept.HiddenCount);
        var ofTheClusterOnly = Owners(
            Refused(
                await SendAsync(
                    Deletion(),
                    groups: new ResourceGroupRoles([new(cluster.ResourceGroupId, TenantRole.Admin)]))));
        Assert.Empty(ofTheClusterOnly.Visible);
        Assert.Equal(1, ofTheClusterOnly.HiddenCount);
        Assert.Equal(needed, Refused(await SendAsync(Change(mode: PostgresReplicationMode.Asynchronous))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(usage, await UsageAsync());
        return;

        static PostgresManagedDatabaseOwners Owners(PostgresCommandError error) =>
            Assert.IsType<PostgresCommandError.KeptByManagedDatabases>(error).owners;
    }

    /// <summary>The reconciler moves the revision of a placement by itself, and that must not refuse a user.</summary>
    [Fact]
    public async Task Progress_of_the_platform_after_the_first_read_refuses_nobody()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        var (raced, next) = (0, true);
        AfterPlacementRead = () =>
        {
            if (!next)
                return Task.CompletedTask;
            next = false;
            raced++;
            return DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.ResourceId == cluster.Id,
                Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        };

        Saved(await SendAsync(Change(instances: 2)));
        next = true;
        Saved(await SendAsync(Deletion()));

        Assert.Equal(2, raced);
        Assert.IsType<DeletingPostgresClusterLifecycle>((await ClusterAsync(Requested)).Lifecycle);
    }

    /// <summary>The fence moves when a plan or a managed database starts to rely on the cluster.</summary>
    [Fact]
    public async Task Another_change_of_the_cluster_after_the_first_read_refuses_the_user()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        var current = new ResourceVersion(cluster.Id, cluster.Revision);
        var conflict = PostgresCommandError.NewConflict(
            cluster.Id,
            PostgresMutationConflictReason.ExpectedRevisionConflict);
        AfterPlacementRead = () => PostgresResources.UpdateOneAsync(
            item => item.Id == cluster.Id,
            Builders<PostgresCluster>.Update.Inc(item => item.PlanningFence, 1));
        var before = await CountsAsync();

        Assert.Equal(conflict, Refused(await SendAsync(Change(instances: 2))));
        Assert.Equal(conflict, Refused(await SendAsync(Deletion())));
        Assert.Equal(
            PostgresCommandError.NewRevisionChanged(cluster.Id),
            Refused(await SendAsync(Change(instances: 2, expected: current))));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task An_automation_actor_changes_and_deletes_only_a_cluster_that_it_accepted()
    {
        await PrepareAsync();
        var cluster = await CreateAsync();
        var before = await CountsAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Change(instances: 2), new Automation()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Deletion(), new Automation()));
        Assert.Equal(
            PostgresCommandError.NewNameNotFound(Requested),
            Refused(
                await SendAsync(
                    Change(
                        instances: 2,
                        accepted: new AcceptedPostgresConfiguration(Id(), TestData.DefaultComputeProfileId)),
                    new Automation())));
        Assert.Equal(
            PostgresCommandError.NewNameNotFound(Requested),
            Refused(await SendAsync(Deletion(accepted: new AcceptedPostgresRemoval(Id(), [])), new Automation())));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(cluster.Revision, (await ClusterAsync(Requested)).Revision);
    }

    /// <summary>The IDs of a command are only the claim of its sender. A user reaches what was authorized by name.</summary>
    [Fact]
    public async Task A_user_cannot_replace_the_authorized_cluster_with_accepted_IDs()
    {
        await PrepareAsync();
        var other = await CreateAsync("other-cluster");
        var cluster = await CreateAsync();

        Saved(await SendAsync(Change(instances: 2, accepted: new AcceptedPostgresConfiguration(other.Id, Id()))));
        Assert.Equal(2, (await ClusterAsync(Requested)).Spec.Instances);

        await ConnectAsync("kept");
        Assert.Equal(
            PostgresCommandError.NewConnectionsNotConfirmed(cluster.Id),
            Refused(await SendAsync(Deletion(accepted: new AcceptedPostgresRemoval(other.Id, [])))));
        Assert.Equal(other.Revision, (await ClusterAsync("other-cluster")).Revision);
    }

    [Fact]
    public async Task The_first_password_stays_out_of_results_logs_records_and_events()
    {
        await PrepareAsync();
        await ApplyDeclarationAsync();
        List<object?> results =
        [
            (await SendAsync(await PreparationAsync())).Value,
            // The Secret is not bound yet.
            (await SendAsync(Change())).Value,
            (await SendAsync(Binding())).Value,
            // The password is encrypted and stored before this refusal.
            await RefusedAfterWritesAsync(Change()),
            (await SendAsync(Change())).Value,
            (await SendAsync(Change(instances: 2))).Value,
            (await SendAsync(Deletion())).Value,
        ];

        Assert.Equal(
            1,
            results.OfType<PostgresCommandOutcome.PostgresCommandRefused>()
                .Count(item => item.Item is PostgresCommandError.BootstrapSecretUnavailable));
        await Leaks.AssertNoneAsync(
            Fixture.Database,
            results,
            "log",
            "Postgres",
            "OutboxMessages",
            "TenantAuditRecords");
    }

    [Fact]
    public async Task A_change_that_is_refused_after_its_writes_leaves_nothing_and_gives_its_quota_back()
    {
        await PrepareAsync();
        var before = await CreateAsync();
        var usage = await UsageAsync();
        var history = await HistoryAsync(before.Id);

        var refused = Assert.IsType<PostgresCommandOutcome.PostgresCommandRefused>(
            await RefusedAfterWritesAsync(Change(instances: 3, storage: 8)));

        Assert.IsType<PostgresCommandError.Placement>(refused.Item);
        Assert.Equal(before.Revision, (await ClusterAsync(Requested)).Revision);
        Assert.Equal(history, await HistoryAsync(before.Id));
        Assert.Equal(usage, await UsageAsync());
        var reservations = await Fixture.Database
            .GetCollection<QuotaReservation>("QuotaReservations")
            .Find(item => item.TenantId == Data.TenantId)
            .ToListAsync();
        Assert.DoesNotContain(reservations, item => item.State is ActiveQuotaReservationState);
        Saved(await SendAsync(Change(instances: 3, storage: 8)));
    }

    private async Task<object?> RefusedAfterWritesAsync(ConfigurePostgres change)
    {
        RefuseAfterWrites = true;
        var result = await SendAsync(change);
        RefuseAfterWrites = false;
        return result.Value;
    }

    private async Task ApplyDeclarationAsync(ManifestFile[]? files = null) => Assert.Equal(
        RepositoryPipelineStatus.ConfigurationApplied,
        (await Apply(files ?? Declaration(), commit: files is null ? "created" : "changed")).Status);

    private async Task AddLargeProfileAsync()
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
    }

    /// <summary>Only a user's start of a prepared cluster has a record, so the comparison with Git leaves it out.</summary>
    private async Task ForgetStartAsync()
    {
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, (await ClusterAsync(Requested)).Id);
        var start = records.First(item => item.ActionId == "pole/postgresql.updated");
        Assert.Empty(start.Changes);
        await Fixture.Database.TenantAuditRecords().DeleteOneAsync(item => item.Id == start.Id);
    }

    private async Task<string[]> HistoryAsync(string id) =>
    [
        .. (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, id)).Select(item => item.ActionId)
        .Where(action => action.StartsWith("pole/postgresql.", StringComparison.Ordinal)),
    ];

    private async Task CreateBackupsAsync()
    {
        Saved(
            await SendAsync(
                new CreateSecret(
                    Data.TenantId,
                    "storage-keys",
                    Group,
                    "",
                    ["access", "secret"],
                    new SecretValues(new Dictionary<string, string> { ["access"] = "id", ["secret"] = "key" }),
                    Scope)));
        Assert.IsType<BackupSaved>(
            Assert.IsType<BackupCommandOutcome>(
                    (await SendAsync(
                        new CreateBackupDestination(
                            Data.TenantId,
                            "storage",
                            Group,
                            "https://storage.example",
                            "tenant-db",
                            "copies",
                            new BackupStorageCredentials("storage-keys", "access", "secret"),
                            Scope))).Value)
                .Value);
        Assert.IsType<BackupSaved>(
            Assert.IsType<BackupCommandOutcome>(
                    (await SendAsync(
                        new CreateBackupPolicy(
                            Data.TenantId,
                            "nightly",
                            new ResourceReference("PostgresCluster", Requested),
                            "storage",
                            "0 2 * * *",
                            7))).Value)
                .Value);
    }

    private Task<BackupPolicy> PolicyAsync() => Fixture.Database
        .GetCollection<BackupPolicy>("BackupPolicies")
        .Find(FilterDefinition<BackupPolicy>.Empty)
        .SingleAsync();

    /// <summary>Records what the reconciler does when nothing of the cluster runs any more.</summary>
    private async Task FinishDeletionAsync(PostgresCluster cluster)
    {
        var deployment = await PlacementAsync(cluster.Name);
        var (now, claim) = (deployment.UpdatedAtUtc.AddSeconds(1), Id());
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == deployment.Id,
            deployment.Start(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    now,
                    now.AddMinutes(2))
                .Complete(
                    deployment.DesiredGeneration,
                    ResourceDeploymentOperation.Delete,
                    claim,
                    [],
                    now.AddSeconds(1)));
        await Services.GetRequiredService<FinalizePostgresClusterDeletion>().Invoke(Data.TenantId, cluster.Id, default);
        Assert.Equal(0, await PostgresResources.CountDocumentsAsync(item => item.Id == cluster.Id));
    }

    private static ManifestFile DeclaredConnection() => new(
        "connection.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: ResourceConnection
          metadata: { name: declared }
          spec:
            source: { kind: PostgresCluster, name: {{Declared}} }
            destination: { kind: PostgresCluster, name: {{Declared}} }
            endpoint: postgres
          """);

    /// <summary>A user connects the cluster to itself: the smallest connection that its deletion must remove.</summary>
    private Task ConnectAsync(string name, string destination = Requested) => Services.ConnectAsync(
        Data,
        name,
        new ResourceReference("PostgresCluster", Requested),
        new ResourceReference("PostgresCluster", destination),
        "postgres");

    private async Task<string> ConfirmationAsync(PostgresCluster cluster)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        return Assert.IsType<string>(
            await Services.GetRequiredService<LoadResourceDeletionConfirmation>()(
                new ResourceDeletionConnectionsRequest(
                    cluster.TenantId,
                    PostgresResourceDeployment.ResourceType,
                    cluster.Id),
                session,
                default));
    }
}
