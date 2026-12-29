// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A user and a declaration change the backups of a database in the same way, and no change erases a copy.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class BackupPolicyCommandTests(
    MongoReplicaSetFixture fixture
) : BackupCommandTestBase(fixture)
{
    private const string Other = "other-storage";
    private const string ForeignGroup = "other-group";
    private const string ForeignKeys = "other-group-keys";
    private int _reads;

    private protected override ComparedResource Resource { get; } = new(
        "BackupPolicy",
        "BackupPolicies",
        "pole.backups/",
        "pole/backup-policy.",
        IsWorkload: false);

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        Decorate<LoadResourceDeploymentPlanningSnapshot>(
            services,
            load => async (
                request, session,
                token) =>
            {
                var read = await load(request, session, token);
                if (Interruption.AfterPlacementRead is { } interrupt)
                    await interrupt(++_reads);
                return read;
            });
    }

    /// <summary>A database has one policy, so the user repeats the creation after the declared one is gone.</summary>
    [Fact]
    public async Task Creation_ends_in_the_same_state()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        var (declared, declaredArchive) = (await PolicyAsync(Declared), await ArchiveAsync(Declared));
        await Policies.DeleteOneAsync(item => item.Id == declared.Id);
        await Archives.DeleteOneAsync(item => item.Id == declaredArchive.Id);
        await Inventory.DeleteOneAsync(item => item.ResourceId == declared.Id);

        Saved(await SendAsync(Backups(Declared, Declared)));

        var (requested, archive) = (await PolicyAsync(Declared), await ArchiveAsync(Declared));
        Assert.NotEqual(declared.Id, requested.Id);
        Assert.Equal(Comparable(declared), Comparable(requested));
        Assert.Equal(Comparable(declaredArchive), Comparable(archive));
        Assert.Equal(["pole/backup-policy.created"], await HistoryAsync(declared.Id));
        Assert.Equal(["pole/backup-policy.created"], await HistoryAsync(requested.Id));
    }

    [Fact]
    public async Task The_same_settings_change_nothing_for_a_user_and_for_Git()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        var declared = await PolicyAsync(Declared);
        var before = await CountsAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        Assert.Equal(before, await CountsAsync());
        Assert.Equal(declared.Revision, (await PolicyAsync(Declared)).Revision);

        await ForgetDeclaredPolicyAsync();
        Saved(await SendAsync(Backups(Declared)));
        var requested = await PolicyAsync(Requested);
        before = await CountsAsync();
        Assert.Equal(
            new BackupSaved(requested.Id, requested.Revision, Changed: false),
            Saved(await SendAsync(Same(Backups(Declared)))));
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Changed_settings_end_in_the_same_state()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        await ApplyAsync(StorageManifest(), PolicyManifest(retentionDays: 14));
        var declared = await PolicyAsync(Declared);

        await ForgetDeclaredPolicyAsync();
        Saved(await SendAsync(Backups(Declared)));
        Saved(await SendAsync(Same(Backups(Declared)) with { RetentionDays = 14 }));

        var requested = await PolicyAsync(Requested);
        Assert.Equal(Comparable(declared), Comparable(requested) with { Name = Declared });
        string[] history = ["pole/backup-policy.created", "pole/backup-policy.updated"];
        Assert.Equal(history, await HistoryAsync(declared.Id));
        Assert.Equal(history, await HistoryAsync(requested.Id));
    }

    /// <summary>The old copies stay in the old storage, so its destination cannot be deleted.</summary>
    [Fact]
    public async Task A_move_to_another_destination_keeps_the_old_archive_and_its_storage()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Saved(await SendAsync(Storage(Other)));
        Saved(await SendAsync(Backups()));
        var original = await PolicyAsync(Requested);

        Saved(await SendAsync(Same(Backups(Other))));

        var moved = await PolicyAsync(Requested);
        Assert.Equal(original.Id, moved.Id);
        Assert.Equal((await DestinationAsync(Other)).Id, moved.DestinationId);
        var archives = await Archives.Find(item => item.PolicyId == moved.Id).ToListAsync();
        Assert.False(Assert.Single(archives, item => item.Id == original.ArchiveId).Active);
        Assert.True(Assert.Single(archives, item => item.Id == moved.ArchiveId).Active);
        foreach (var name in new[] { Requested, Other })
            Assert.IsType<BackupDestinationInUse>(
                Refused(await SendAsync(new DeleteBackupDestination(Data.TenantId, name))));
    }

    [Fact]
    public async Task A_removal_stops_the_policy_once_and_keeps_its_archive()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Saved(await SendAsync(Backups()));
        var command = new DeleteBackupPolicy(Data.TenantId, Requested);

        Assert.True(Saved(await SendAsync(command)).Changed);
        Assert.False(Saved(await SendAsync(command)).Changed);

        var stopping = await PolicyAsync(Requested);
        Assert.IsType<StoppingBackupPolicy>(stopping.Lifecycle);
        Assert.Equal(1, await Archives.CountDocumentsAsync(item => item.PolicyId == stopping.Id));
        Assert.Equal(
            ["pole/backup-policy.created", "pole/backup-policy.deletion-requested"],
            await HistoryAsync(stopping.Id));
        Assert.IsType<BackupPolicyStopping>(Refused(await SendAsync(Same(Backups()) with { RetentionDays = 14 })));
        Assert.IsType<BackupDestinationInUse>(
            Refused(await SendAsync(new DeleteBackupDestination(Data.TenantId, Requested))));
    }

    [Fact]
    public async Task Git_removes_a_policy_in_the_same_way()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());

        var run = await RemoveFromRepositoryAsync([.. PostgresSnapshot(), StorageManifest()]);

        Assert.IsType<GitRunWaitingCleanup>(run.State);
        var stopping = await PolicyAsync(Declared);
        Assert.IsType<StoppingBackupPolicy>(stopping.Lifecycle);
        Assert.Equal(1, await Archives.CountDocumentsAsync(item => item.PolicyId == stopping.Id));
        Assert.Equal(
            ["pole/backup-policy.created", "pole/backup-policy.deletion-requested"],
            await HistoryAsync(stopping.Id));
    }

    /// <summary>A user is refused with the version that they saw, and Git with the one in the approved plan.</summary>
    [Fact]
    public async Task Git_does_not_remove_a_policy_that_changed_after_the_approval()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());

        var run = await RunRemovalAsync(
            [.. PostgresSnapshot(), StorageManifest()],
            () => Policies.UpdateOneAsync(
                item => item.Name == Declared,
                Builders<BackupPolicy>.Update.Inc(item => item.Revision, 1)));

        Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        Assert.IsNotType<StoppingBackupPolicy>((await PolicyAsync(Declared)).Lifecycle);
    }

    /// <summary>`BackupWriteApiTests` has the same creations of a user.</summary>
    [Theory]
    [InlineData("metadata: { name: from-gitops }", "metadata: { name: Not-a-name }", "metadata.name")]
    [InlineData("kind: PostgresCluster, name: database", "kind: Secret, name: storage-keys", "spec.service")]
    public async Task A_manifest_with_an_invalid_name_or_without_a_database_is_refused(
        string valid,
        string refused,
        string field)
    {
        await PrepareAsync();
        var policy = PolicyManifest();
        Assert.Contains(valid, policy.Content, StringComparison.Ordinal);

        var result = await Apply(
        [
            .. PostgresSnapshot(), StorageManifest(),
            policy with { Content = policy.Content.Replace(valid, refused, StringComparison.Ordinal) },
        ]);

        Assert.Equal(RepositoryPipelineStatus.InvalidSnapshot, result.Status);
        Assert.Equal(field, Assert.Single(result.Snapshot.Diagnostics).Field);
        Assert.Equal(0, await Destinations.CountDocumentsAsync(FilterDefinition<BackupDestination>.Empty));
        await AssertNoPolicyAsync();
    }

    /// <summary>Git stores a destination before the binding of its keys, and no backups without that binding.</summary>
    [Fact]
    public async Task A_manifest_with_a_key_that_the_secret_does_not_have_sets_up_no_backups()
    {
        await PrepareAsync();
        var storage = StorageManifest();

        var result = await Apply(
        [
            .. PostgresSnapshot(), PolicyManifest(),
            storage with
            {
                Content = storage.Content
                    .Replace("secretAccessKeyKey: secret", "secretAccessKeyKey: absent", StringComparison.Ordinal)
                    .Replace("secret: secret }", "absent: absent }", StringComparison.Ordinal),
            },
        ]);

        await AssertBlockedAsync(result, "DeclarationDependencyBlocked");
        var receipts = await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.RunId == result.Context!.RunId)
            .ToListAsync();
        Assert.Contains(receipts, item => item is { Kind: "SecretBinding", Blocker: "SecretKeyUnavailable" });
        Assert.Empty((await SecretAsync()).Bindings);
        await AssertNoPolicyAsync();
    }

    [Fact]
    public async Task Git_cannot_remove_a_destination_while_an_archive_uses_it()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        await ApplyAsync(StorageManifest(), StorageManifest("second"), PolicyManifest("second"));

        // No policy uses the first destination now, but the copies made before the move are there.
        var run = await RunRemovalAsync([.. PostgresSnapshot(), StorageManifest("second"), PolicyManifest("second")]);

        Assert.True(
            run.Diagnostics.Any(item => item.Code == "destination-in-use"),
            $"{run.State}: {string.Join(", ", run.Diagnostics.Select(item => item.Code))}");
        var kept = await DestinationAsync(Declared);
        Assert.Equal(1, await Archives.CountDocumentsAsync(item => item.DestinationId == kept.Id));
    }

    /// <summary>The texts belong to the console; the plan has only codes, which cannot name a hidden resource.</summary>
    [Fact]
    public async Task A_plan_warns_about_a_move_and_about_a_removal_and_not_about_other_changes()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), StorageManifest(Other), PolicyManifest());

        Assert.Equal(
            ["BackupCopiesStayAfterMove", "BackupWaitsForSchedule"],
            await WarningsAsync(StorageManifest(), StorageManifest(Other), PolicyManifest(Other)));
        Assert.Contains("BackupsStop", await WarningsAsync(StorageManifest(), StorageManifest(Other)));
        Assert.Empty(await WarningsAsync(StorageManifest(), StorageManifest(Other), PolicyManifest(retentionDays: 14)));
        Assert.Empty(await WarningsAsync(StorageManifest(), StorageManifest(Other), PolicyManifest()));

        async Task<string[]> WarningsAsync(params ManifestFile[] files) =>
        [
            .. (await PlanAsync(files)).Operations
            .Where(item => item.Resource.Kind == BackupDeclarationKinds.Policy)
            .SelectMany(item => item.Warnings)
        ];
    }

    [Fact]
    public async Task A_plan_shows_a_move_to_a_destination_that_the_same_commit_adds()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());

        var plan = await PlanAsync(StorageManifest(), StorageManifest(Other), PolicyManifest(Other));

        var move = Assert.Single(plan.Operations, item => item.Resource.Kind == BackupDeclarationKinds.Policy);
        Assert.Equal(["BackupCopiesStayAfterMove", "BackupWaitsForSchedule"], move.Warnings.ToArray());
    }

    [Fact]
    public async Task An_approved_plan_creates_the_destination_and_moves_the_policy_to_it()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        var before = await PolicyAsync(Declared);

        var run = await RunRemovalAsync(
            [.. PostgresSnapshot(), StorageManifest(), StorageManifest(Other), PolicyManifest(Other)]);

        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(run.State).Completion);
        var moved = await PolicyAsync(Declared);
        Assert.Equal((await DestinationAsync(Other)).Id, moved.DestinationId);
        Assert.NotEqual(before.ArchiveId, moved.ArchiveId);
        Assert.False((await Archives.Find(item => item.Id == before.ArchiveId).SingleAsync()).Active);
    }

    /// <summary>
    ///     The plan cannot check the group and the scope of a destination that does not exist yet, so the run does it. In
    ///     one repository the manifests already contradict each other, so the database belongs to another source here.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_run_refuses_a_move_to_a_new_destination_outside_the_group_or_the_scope(bool otherGroup)
    {
        await PrepareAsync();
        await ApplyAsync(
            new ManifestFile(
                "other-group.yaml",
                $$"""
                  apiVersion: gitops.vpole.cloud/v1alpha1
                  kind: ResourceGroup
                  metadata: { name: {{ForeignGroup}} }
                  spec: { description: Another group }
                  """));
        var group = otherGroup ? ForeignGroup : Group;
        await SupplyKeysAsync(ForeignKeys, group, scope: null);
        var backups = Id();
        var applied = await Apply([StorageManifest(), PolicyManifest()], backups);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, applied.Status);
        var before = await PolicyAsync(Declared);

        var run = await RunRemovalAsync(
            [StorageManifest(), InDefaultScope(StorageManifest(Other), group), PolicyManifest(Other)],
            sourceId: backups);

        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.Contains(run.Diagnostics, item => item.Code == "destination-in-another-scope");
        await DestinationAsync(Other);
        var kept = await PolicyAsync(Declared);
        Assert.Equal((before.DestinationId, before.Revision), (kept.DestinationId, kept.Revision));
        Assert.True((await ArchiveAsync(Declared)).Active);
        Assert.Equal(1, await Archives.CountDocumentsAsync(FilterDefinition<BackupArchive>.Empty));
    }

    /// <summary>An approved run adopts before it creates, so the destination has to exist before the adoption.</summary>
    [Fact]
    public async Task A_policy_of_a_user_is_adopted_after_its_new_destination_and_not_together_with_it()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Saved(await SendAsync(Backups(name: Declared)));
        var manual = await PolicyAsync(Declared);
        var backups = Id();
        ManifestFile[] storage = [StorageManifest("unrelated"), StorageManifest(Other)];
        ManifestFile[] both = [.. storage, PolicyManifest(Other)];
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply([StorageManifest("unrelated")], backups)).Status);

        var refused = Assert.IsType<GitPreviewRejected>(await PlanAdoptionAsync(backups, manual, both));

        Assert.Equal(
            "destination-not-created",
            DeclarationFailureDiagnostics.Code(
                refused.Failure,
                Services.GetRequiredService<DeclarativeProviderRegistry>().Find(BackupDeclarationKinds.Policy)!));
        Assert.Equal(manual.Id, refused.Resource?.ResourceId);
        Assert.Equal(manual, await PolicyAsync(Declared));

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(storage, backups)).Status);
        var plan = Assert.IsType<GitOperationPreview>(await PlanAdoptionAsync(backups, manual, both));
        var identity = plan.Source.Source;
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await Services.GetRequiredService<GitLifecyclePreviews>()
                .ConfirmAsync(
                    new ConfirmLifecyclePreview(identity, plan.Id, plan.Revision, Data.UserId),
                    TestAuditActors.User,
                    default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>().ProcessAsync(identity, default);

        var run = (await Services.GetRequiredService<GitRepositorySources>()
            .RunAsync(identity.TenantId, identity.SourceId, scheduled.RunId, default))!;
        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(run.State).Completion);
        var adopted = await PolicyAsync(Declared);
        Assert.Equal((manual.Id, (await DestinationAsync(Other)).Id), (adopted.Id, adopted.DestinationId));
    }

    private async Task<object?> PlanAdoptionAsync(
        string sourceId,
        BackupPolicy policy,
        ManifestFile[] files)
    {
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, sourceId, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, files, "adoption");
        return (await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewAdoption(
                        [new GitResourceIdentity(BackupDeclarationKinds.Policy, policy.Name, policy.Id)])),
                default)).Value;
    }

    [Fact]
    public async Task A_database_has_one_policy_and_a_name_is_taken_once()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SendAsync(Backups())));

        Assert.Single(results, result => result.Value is BackupCommandOutcome { Value: BackupSaved });
        Assert.IsType<BackupPolicySourceAlreadyBound>(Refused(await SendAsync(Backups(name: "second"))));
        Assert.Equal(1, await Policies.CountDocumentsAsync(FilterDefinition<BackupPolicy>.Empty));
        Assert.Equal(1, await Archives.CountDocumentsAsync(FilterDefinition<BackupArchive>.Empty));
    }

    /// <summary>
    ///     The database changes after the transaction read its placement. The fence of the placement conflicts with that
    ///     change, so the transaction starts again and the archive describes the database as it is.
    /// </summary>
    [Fact]
    public async Task A_new_archive_accepts_a_database_that_changed_after_its_read()
    {
        var database = await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Interruption.AfterPlacementRead = read => read == 1 ? ChangeDatabaseAsync() : Task.CompletedTask;

        Saved(await SendAsync(Backups()));

        Assert.Equal(2, _reads);
        Assert.Equal(database.Revision + 1, (await ArchiveAsync(Requested)).SourceRevision);

        async Task ChangeDatabaseAsync()
        {
            await PostgresResources.UpdateOneAsync(
                item => item.Id == database.Id,
                Builders<PostgresCluster>.Update.Inc(item => item.Revision, 1));
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.ResourceId == database.Id,
                Builders<ResourceDeployment>.Update
                    .Inc(item => item.Revision, 1)
                    .Inc(item => item.ResourceRevision, 1));
        }
    }

    [Fact]
    public async Task A_failure_leaves_neither_the_policy_nor_its_archive()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));

        FailEvents = true;
        await Assert.ThrowsAsync<InjectedOutboxFailure>(() => SendAsync(Backups()));

        await AssertNoPolicyAsync();
    }

    [Fact]
    public async Task An_incomplete_request_is_refused_before_any_lookup()
    {
        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Backups(name: new string('a', 31)),
                     Backups() with { Service = null! },
                     Backups() with { Destination = null! },
                     Backups() with { Schedule = "every day" },
                     Backups() with { RetentionDays = 0 },
                     Same(Backups()) with { Destination = "" },
                     Same(Backups()) with { Schedule = null! },
                 })
            Assert.IsType<RequestValidationRejected>(Rejection(await SendAsync(command)));
        await AssertNoPolicyAsync();
    }

    /// <summary>The group of the database decides first; a destination that the user cannot see does not exist.</summary>
    [Fact]
    public async Task A_user_needs_the_permission_for_the_database_and_for_the_destination()
    {
        var database = await PrepareAsync();
        Saved(await SendAsync(Storage()));
        var elsewhere = Id();
        await Destinations.UpdateManyAsync(
            FilterDefinition<BackupDestination>.Empty,
            Builders<BackupDestination>.Update.Set(item => item.ResourceGroupId, elsewhere));

        foreach (var (group, destination) in new[]
                 {
                     (TenantRole.Viewer, TenantRole.Member), (TenantRole.Member, TenantRole.Viewer),
                 })
            Assert.Equal(
                BackupsPermissions.Write,
                Assert.IsType<TenantPermissionRequired>(
                        Rejection(
                            await SendAsync(
                                Backups(),
                                Roles((database.ResourceGroupId, group), (elsewhere, destination)))))
                    .Permission);
        Assert.IsType<TenantResourceNotFound>(
            Rejection(await SendAsync(Backups(), Roles((database.ResourceGroupId, TenantRole.Member)))));
        Assert.IsType<TenantResourceNotFound>(
            Rejection(await SendAsync(Backups(), Roles((elsewhere, TenantRole.Member)))));
        await AssertNoPolicyAsync();
    }

    /// <summary>Another destination takes the name between the check of the roles and the handler.</summary>
    [Fact]
    public async Task A_command_uses_the_destination_that_was_authorized_and_not_the_one_with_its_name_now()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Saved(await SendAsync(Storage(Other)));
        var first = await DestinationAsync(Requested);
        var second = await DestinationAsync(Other);

        SwapNamesOnce(first, second);
        Saved(await SendAsync(Backups()));
        Assert.Equal(first.Id, (await PolicyAsync(Requested)).DestinationId);

        // The first destination has the other name now, and gives it back while the command waits.
        SwapNamesOnce(first with { Name = Other }, second with { Name = Requested });
        Saved(await SendAsync(Same(Backups())));
        Assert.Equal(second.Id, (await PolicyAsync(Requested)).DestinationId);

        void SwapNamesOnce(BackupDestination left, BackupDestination right) => Interruption.AfterAuthorization
            = async _ =>
            {
                Interruption.AfterAuthorization = null;
                foreach (var (id, name) in new[]
                         {
                             (left.Id, "moving"), (right.Id, left.Name), (left.Id, right.Name),
                         })
                    await Destinations.UpdateOneAsync(
                        item => item.Id == id,
                        Builders<BackupDestination>.Update.Set(item => item.Name, name));
            };
    }

    [Fact]
    public async Task Another_version_than_the_one_a_user_saw_is_refused()
    {
        await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Saved(await SendAsync(Backups()));
        var current = await PolicyAsync(Requested);
        var stale = new ResourceVersion(current.Id, current.Revision + 1);

        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Same(Backups()) with { RetentionDays = 14, ExpectedVersions = [stale] },
                     new DeleteBackupPolicy(Data.TenantId, Requested, [stale]),
                 })
            Assert.Equal(new BackupRevisionChanged(current.Id), Refused(await SendAsync(command)));

        Assert.Equal(current.Revision, (await PolicyAsync(Requested)).Revision);
        Assert.True(
            Saved(
                    await SendAsync(
                        Same(Backups()) with
                        {
                            RetentionDays = 14,
                            ExpectedVersions = [new ResourceVersion(current.Id, current.Revision)],
                        }))
                .Changed);
    }

    [Fact]
    public async Task A_user_cannot_change_what_Git_owns()
    {
        await PrepareAsync();
        await ApplyAsync(StorageManifest(), PolicyManifest());
        var current = await PolicyAsync(Declared);

        foreach (var command in new IMediatorRequest<BackupCommandOutcome>[]
                 {
                     Same(Backups(Declared, Declared)) with { RetentionDays = 14 },
                     new DeleteBackupPolicy(
                         Data.TenantId,
                         Declared,
                         Accepted: new AcceptedBackupVersion(current.Id, current.Revision)),
                 })
            Assert.IsType<BackupPolicyGitOwned>(Refused(await SendAsync(command)));

        Assert.Equal(current.Revision, (await PolicyAsync(Declared)).Revision);
    }

    [Fact]
    public async Task Only_the_authorization_gives_a_user_IDs_and_an_automation_actor_must_bring_its_own()
    {
        var database = await PrepareAsync();
        Saved(await SendAsync(Storage()));
        Saved(await SendAsync(Storage(Other)));
        var other = (await DestinationAsync(Other)).Id;

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Backups(), new Automation()));
        Saved(
            await SendAsync(
                Backups() with
                {
                    Accepted = new AcceptedBackupPolicyCreation(
                        Id(),
                        new AuthorizedResource("pole/web-service", Id()),
                        other),
                }));
        Saved(
            await SendAsync(
                Same(Backups()) with { RetentionDays = 14, Accepted = new AcceptedBackupPolicy(Id(), other) }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Same(Backups()), new Automation()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(
            new DeleteBackupPolicy(Data.TenantId, Requested),
            new Automation()));

        var stored = await PolicyAsync(Requested);
        Assert.Equal(database.Id, stored.ResourceId);
        Assert.Equal((await DestinationAsync(Requested)).Id, stored.DestinationId);
        Assert.Equal(14, stored.RetentionDays);
    }

    private static ManifestFile InDefaultScope(ManifestFile storage, string group) => storage with
    {
        Content = storage.Content
            .Replace($"resourceGroup: {Group}", $"resourceGroup: {group}", StringComparison.Ordinal)
            .Replace($"  isolationScope: {Scope}\n", "", StringComparison.Ordinal)
            .Replace($"secret: {Keys}", $"secret: {ForeignKeys}", StringComparison.Ordinal),
    };

    /// <summary>Makes room for a user's policy: the declared one and its archive disappear, its history stays.</summary>
    private async Task ForgetDeclaredPolicyAsync()
    {
        await Policies.DeleteManyAsync(FilterDefinition<BackupPolicy>.Empty);
        await Archives.DeleteManyAsync(FilterDefinition<BackupArchive>.Empty);
    }

    private async Task<BackupArchive> ArchiveAsync(string policy)
    {
        var id = (await PolicyAsync(policy)).ArchiveId;
        return await Archives.Find(item => item.Id == id).SingleAsync();
    }

    private async Task<IEnumerable<string>> HistoryAsync(string id) =>
        (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, id)).Select(item => item.ActionId);

    private async Task AssertNoPolicyAsync()
    {
        Assert.Equal(0, await Policies.CountDocumentsAsync(FilterDefinition<BackupPolicy>.Empty));
        Assert.Equal(0, await Archives.CountDocumentsAsync(FilterDefinition<BackupArchive>.Empty));
    }

    /// <summary>A policy without its own IDs, times, trace and planning fence.</summary>
    private static BackupPolicy Comparable(BackupPolicy policy) => policy with
    {
        Id = "", ArchiveId = "", Dispatch = null!, PlanningFence = 0,
    };

    private static BackupArchive Comparable(BackupArchive archive) => archive with
    {
        Id = "", PolicyId = "", ServerName = "", CreatedAt = default, History = null!,
    };

    private static ResourceGroupRoles Roles(params (string Group, TenantRole Role)[] roles) =>
        new(roles.ToDictionary(item => item.Group, item => item.Role));
}
