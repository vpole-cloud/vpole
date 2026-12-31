// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Npgsql;
using Pole.Features.Backups.Contracts;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Postgres.Application.Backups;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Tests.Kubernetes.Infrastructure;
using Xunit;
using PostgresCluster = Pole.Features.Postgres.Domain.PostgresCluster;

namespace Pole.Features.Postgres.Tests.Kubernetes;

/// <summary>
///     vPole stops a deleted cluster with the hibernation of CloudNativePG: its pods go away, its volumes stay, and the
///     same cluster comes back. How long a step takes is recorded and not asserted.
/// </summary>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "Postgres")]
public sealed class PostgresHibernationKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    private const string Hibernation = "cnpg.io/hibernation";
    private const string ClusterLabel = "cnpg.io/cluster";
    private const string Hibernated = "Hibernated";
    private const string WaitingForHealthy = "WaitingForHealthy";
    private const string Healthy = "Cluster in healthy state";
    private const string StorageServer = "s3";
    private const string StorageSecret = "archive-access";
    private const string StorageBucket = "backups";
    private const int StoragePort = 9000;
    private const string Fence = "cnpg.io/fencedInstances";
    private const string PodLimit = "pod-limit";
    private const string Client = "client";

    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan StopLimit = TimeSpan.FromMinutes(5);

    [KubernetesFact("cnpg")]
    public async Task One_instance_stops_with_its_volume_and_returns_with_its_data()
    {
        var journal = new TestPhaseJournal(nameof(One_instance_stops_with_its_volume_and_returns_with_its_data));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(25));
        var ct = timeout.Token;
        using var subject = await CreateAsync(1, PostgresReplicationMode.Asynchronous, ct);
        Step(journal, "created");
        await WriteAsync(subject, "before", ct);
        var claims = await ClaimsAsync(subject, ct);
        var claim = Assert.Single(claims);
        var service = await ServiceAsync(subject, ct);

        await StopAsync(subject, generation: 2, ct);
        Step(journal, "stopped");
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        // An update that began before the deletion must not start the cluster.
        Assert.Equal(PostgresClusterApplyOutcome.StoppedLater, await ApplyAsync(subject, generation: 1, ct));
        await AssertStaysAsync(IsStoppedAsync, TimeSpan.FromSeconds(20), ct);

        Step(journal, "start requested");
        await StartAsync(subject, generation: 3, ct);
        Assert.Equal(PostgresClusterStopOutcome.StartedLater, await RequestStopAsync(subject, generation: 2, ct));
        await WaitUntilRunningAsync(subject, 1, ct);
        Step(journal, "started");
        Assert.Equal(["before"], await ReadAsync(subject, ct));
        Step(journal, "answered");
        await WriteAsync(subject, "after", ct);
        Assert.Equal(["before", "after"], await ReadAsync(subject, ct));
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));
        var restored = await ServiceAsync(subject, ct);
        Assert.Equal(service.Metadata.Uid, restored.Metadata.Uid);
        Assert.Equal(service.Spec.ClusterIP, restored.Spec.ClusterIP);
        // The password is checked at all, so the reads above prove that it is still the same.
        await AssertRefusedPasswordAsync(subject, ct);

        // An administrator can stop a cluster too, and vPole starts only what it has stopped itself.
        await SetHibernationAsync(subject, "on", ct);
        await WaitUntilStoppedAsync(subject, ct);
        await ApplyAppliedAsync(subject, subject.Cluster, generation: 4, ct);
        var applied = await ReadClusterAsync(subject, ct);
        Assert.Equal("4", (string?)applied["metadata"]!["labels"]![PoleMetadataKeys.DeploymentGeneration]);
        Assert.Equal("on", (string?)applied["metadata"]!["annotations"]![Hibernation]);
        await AssertStaysAsync(IsStoppedAsync, TimeSpan.FromSeconds(20), ct);
        await DeleteStoppedAsync(subject, [claim], ct);
        Step(journal, "erased");
        return;

        async Task<bool> IsStoppedAsync() => await StopReasonAsync(subject, ct) == Hibernated &&
            (await PodsAsync(subject, ct)).Count == 0;
    }

    /// <summary>Synchronous replication is the strictest mode: without a second instance nothing can be committed.</summary>
    [KubernetesFact("cnpg", "topology")]
    public async Task Three_synchronous_instances_return_also_from_an_interrupted_stop()
    {
        var journal = new TestPhaseJournal(nameof(Three_synchronous_instances_return_also_from_an_interrupted_stop));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var ct = timeout.Token;
        using var subject = await CreateAsync(3, PostgresReplicationMode.SynchronousHa, ct);
        Step(journal, "created");
        await WriteAsync(subject, "before", ct);
        var claims = await ClaimsAsync(subject, ct);
        Assert.Equal(3, claims.Count);

        await StopAsync(subject, generation: 2, ct);
        Step(journal, "stopped");
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        Step(journal, "start requested");
        await StartAsync(subject, generation: 3, ct);
        await WaitUntilRunningAsync(subject, 3, ct);
        Step(journal, "started");
        Assert.Equal(["before"], await ReadAsync(subject, ct));
        await WriteAsync(subject, "after", ct);
        Step(journal, "committed");
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        // The operator removes the primary first and the others one after the other.
        Assert.Equal(PostgresClusterStopOutcome.Stopped, await RequestStopAsync(subject, generation: 4, ct));
        await TestWait.UntilAsync(
            async _ => (await PodsAsync(subject, ct)).Any(pod => pod.Metadata.DeletionTimestamp is not null),
            StopLimit,
            "The operator did not begin to stop the cluster.",
            ct);
        Assert.Contains(await PodsAsync(subject, ct), pod => pod.Metadata.DeletionTimestamp is null);
        await StartAsync(subject, generation: 5, ct);
        Step(journal, "stop interrupted");
        await WaitUntilRunningAsync(subject, 3, ct);
        Step(journal, "started after the interruption");
        Assert.Equal(["before", "after"], await ReadAsync(subject, ct));
        await WriteAsync(subject, "last", ct);
        Assert.Equal(["before", "after", "last"], await ReadAsync(subject, ct));
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        await StopAsync(subject, generation: 6, ct);
        await DeleteStoppedAsync(subject, claims, ct);
        Step(journal, "erased");
    }

    [KubernetesFact("cnpg")]
    public async Task Unhealthy_cluster_keeps_its_pod_until_it_is_healthy()
    {
        var journal = new TestPhaseJournal(nameof(Unhealthy_cluster_keeps_its_pod_until_it_is_healthy));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        var ct = timeout.Token;
        using var subject = await CreateAsync(1, PostgresReplicationMode.Asynchronous, ct);
        await WriteAsync(subject, "before", ct);
        var pod = Assert.Single(await PodsAsync(subject, ct)).Metadata.Uid;

        var enlarged = await MakeUnhealthyAsync(subject, ct);
        Step(journal, "unhealthy");

        Assert.Equal(PostgresClusterStopOutcome.Stopped, await RequestStopAsync(subject, generation: 3, ct));
        await WaitForStopReasonAsync(subject, WaitingForHealthy, ct);
        await AssertStaysAsync(RunsUnchangedAsync, TimeSpan.FromSeconds(20), ct);
        Assert.Equal(["before"], await ReadAsync(subject, ct));

        await ApplyAppliedAsync(subject, enlarged, generation: 4, ct);
        await WaitForStopReasonAsync(subject, null, ct);
        await AssertStaysAsync(RunsUnchangedAsync, TimeSpan.FromSeconds(10), ct);

        Assert.Equal(PostgresClusterStopOutcome.Stopped, await RequestStopAsync(subject, generation: 5, ct));
        await WaitForStopReasonAsync(subject, WaitingForHealthy, ct);
        await Kubernetes.CoreV1.DeleteNamespacedResourceQuotaAsync(PodLimit, NamespaceName, cancellationToken: ct);
        Step(journal, "repaired");
        // Kubernetes tries a job that it could not start again only after a growing delay.
        await TestWait.UntilAsync(
            async _ => await StopReasonAsync(subject, ct) == Hibernated && (await PodsAsync(subject, ct)).Count == 0,
            TimeSpan.FromMinutes(15),
            "The repaired cluster did not stop by itself.",
            ct,
            TimeSpan.FromSeconds(1));
        Step(journal, "stopped");
        Assert.Equal(2, (await ClaimsAsync(subject, ct)).Count);
        return;

        async Task<bool> RunsUnchangedAsync() => (await PodsAsync(subject, ct)).Any(item =>
            item.Metadata.Uid == pod && item.Metadata.DeletionTimestamp is null);
    }

    /// <summary>Measures when each sign of a fence appears. The fence is lifted after the last one.</summary>
    [KubernetesFact("cnpg")]
    public Task Short_fence_ends_an_open_session_of_a_cluster_that_cannot_stop() => EndsAnOpenSessionAsync(
        nameof(Short_fence_ends_an_open_session_of_a_cluster_that_cannot_stop),
        (
            subject, journal,
            ct) => FenceShortlyAsync(subject, journal, untilSessionsEnd: true, ct));

    /// <summary>Measures the same with one deletion of the pod, which the operator creates again on its volume.</summary>
    [KubernetesFact("cnpg")]
    public Task Deleted_pod_ends_an_open_session_of_a_cluster_that_cannot_stop() => EndsAnOpenSessionAsync(
        nameof(Deleted_pod_ends_an_open_session_of_a_cluster_that_cannot_stop),
        async (
            subject, journal,
            ct) =>
        {
            var pod = Assert.Single(await PodsAsync(subject, ct));
            await Kubernetes.CoreV1.DeleteNamespacedPodAsync(
                pod.Metadata.Name,
                NamespaceName,
                body: new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = pod.Metadata.Uid } },
                cancellationToken: ct);
            Step(journal, "pod deleted");
        });

    /// <summary>A replica is missing, so the operator waits. The fence must not make a replica the primary.</summary>
    [KubernetesFact("cnpg", "topology")]
    public async Task Short_fence_ends_an_open_session_of_three_instances_without_one_replica()
    {
        var journal = new TestPhaseJournal(
            nameof(Short_fence_ends_an_open_session_of_three_instances_without_one_replica));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var ct = timeout.Token;
        using var subject = await CreateAsync(3, PostgresReplicationMode.SynchronousHa, ct);
        await NameStateOnFailureAsync(
            journal,
            subject,
            async () =>
            {
                await WriteAsync(subject, "before", ct);
                await AllowClientAsync(subject, ct);
                await StartWritingAsync(subject, journal, ct);
                var primary = await PrimaryAsync(subject, ct);
                await AllowPodsAsync(await CountPodsAsync(ct) - 1, ct);
                await Kubernetes.CoreV1.DeleteNamespacedPodAsync(
                    (await PodsAsync(subject, ct)).First(pod => pod.Metadata.Name != primary).Metadata.Name,
                    NamespaceName,
                    cancellationToken: ct);
                await TestWait.UntilAsync(
                    async _ => (await PodsAsync(subject, ct)).Count == 2 && await PhaseAsync(subject, ct) != Healthy,
                    StopLimit,
                    "The cluster stayed healthy without its replica.",
                    ct);

                await CloseAsync(subject, journal, ct);
                await FenceShortlyAsync(subject, journal, untilSessionsEnd: true, ct);
                await AssertSessionEndedAsync(subject, journal, 2, ct);
                Assert.Equal(primary, await PrimaryAsync(subject, ct));

                await StopAfterRepairAsync(subject, journal, ct);
                await StartAsync(subject, generation: 4, ct);
                await WaitUntilRunningAsync(subject, 3, ct);
                Step(journal, "restored");
                Assert.Equal(["before"], await ReadAsync(subject, ct));
                await WriteAsync(subject, "after", ct);
            });
    }

    /// <summary>The operator can begin to stop just before the fence. The stop then has to go on after it.</summary>
    [KubernetesFact("cnpg", "topology")]
    public async Task Short_fence_during_a_stop_only_delays_it()
    {
        var journal = new TestPhaseJournal(nameof(Short_fence_during_a_stop_only_delays_it));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var ct = timeout.Token;
        using var subject = await CreateAsync(3, PostgresReplicationMode.SynchronousHa, ct);
        await NameStateOnFailureAsync(
            journal,
            subject,
            async () =>
            {
                await WriteAsync(subject, "before", ct);
                Assert.Equal(PostgresClusterStopOutcome.Stopped, await RequestStopAsync(subject, generation: 2, ct));
                Step(journal, "stop requested");
                await TestWait.UntilAsync(
                    async _ => (await PodsAsync(subject, ct)).Any(pod => pod.Metadata.DeletionTimestamp is not null),
                    StopLimit,
                    "The operator did not begin to stop the cluster.",
                    ct);
                await FenceShortlyAsync(subject, journal, untilSessionsEnd: false, ct);
                await WaitUntilStoppedAsync(subject, ct);
                Step(journal, "stopped");

                await StartAsync(subject, generation: 3, ct);
                await WaitUntilRunningAsync(subject, 3, ct);
                Step(journal, "restored");
                Assert.Equal(["before"], await ReadAsync(subject, ct));
                await WriteAsync(subject, "after", ct);
            });
    }

    [KubernetesFact("cnpg", "cert-manager")]
    public async Task Scheduled_backups_pause_while_stopped_and_return_after_the_start()
    {
        var journal = new TestPhaseJournal(nameof(Scheduled_backups_pause_while_stopped_and_return_after_the_start));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        var ct = timeout.Token;
        await CreateStorageAsync(ct);
        using var subject = await CreateAsync(1, PostgresReplicationMode.Asynchronous, ct, withBackups: journal);
        await NameStateOnFailureAsync(journal, subject, MeasureAsync);
        return;

        async Task MeasureAsync()
        {
            await WriteAsync(subject, "before", ct);
            // Without a new segment PostgreSQL archives only after some minutes.
            await QueryAsync(subject, subject.Password, "SELECT pg_switch_wal()::text", ct);
            await WaitForPolicyAsync();
            var first = await WaitForBackupAsync("completed", []);
            Step(journal, "first backup");

            // A backup begins with a slow checkpoint, so these pages keep the next one running until the stop.
            var before = (await BackupsAsync()).Select(Name).ToHashSet();
            await QueryAsync(
                subject,
                subject.Password,
                """
                CREATE TABLE ballast (id int, value text);
                INSERT INTO ballast SELECT id, md5(id::text) FROM generate_series(1, 400000) id;
                SELECT count(*)::text FROM ballast;
                """,
                ct);
            var running = await WaitForAsync(
                backup => !before.Contains(Name(backup)) &&
                    (string?)backup["status"]?["phase"] is "started" or "running",
                "No new backup runs.");
            await StopAsync(subject, generation: 2, ct);
            // It ends without a pod, so nothing waits for it for seven days.
            await WaitForAsync(
                backup => Name(backup) == Name(running) && (string?)backup["status"]?["phase"] == "failed",
                "The backup of the stopped cluster did not end.");
            Step(journal, "interrupted backup");
            var whenStopped = (await BackupsAsync()).Select(Name).ToHashSet();
            var failed = await WaitForBackupAsync("failed", whenStopped);
            Assert.Contains("hibernated", (string?)failed["status"]!["error"], StringComparison.Ordinal);
            Step(journal, "failed backup");

            Assert.IsType<BackupPolicyPending>(await ApplyPolicyAsync());
            // The operator can still finish a pass that it began before the change.
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var whenSuspended = (await BackupsAsync()).Select(Name).ToHashSet();
            await AssertStaysAsync(
                async () => (await BackupsAsync()).All(backup => whenSuspended.Contains(Name(backup))),
                TimeSpan.FromSeconds(75),
                ct);

            await StartAsync(subject, generation: 3, ct);
            await WaitUntilRunningAsync(subject, 1, ct);
            Assert.Equal(["before"], await ReadAsync(subject, ct));
            await WaitForPolicyAsync();
            Step(journal, "resumed");
            await WaitForBackupAsync("completed", whenSuspended);
            Step(journal, "backup after the start");
            Assert.Contains(
                await BackupsAsync(),
                backup => Name(backup) == Name(first) && (string?)backup["status"]?["phase"] == "completed");

            // What the page of the backups gets: the interrupted copies failed, but not because of the storage, and a later
            // good copy ends that state.
            var history = Assert.IsType<BackupHistoryBatch>(
                (await subject.Backups.ReadHistoryAsync(
                    new ReadBackupHistoryRequest(
                        subject.Policy.PolicyId,
                        subject.Archive,
                        new LiveNativeBackupHistory(),
                        new BeginNativeBackupHistory()),
                    ct)).Value);
            var interrupted = Assert.Single(history.Changes, change => change.NativeUid == Uid(running));
            Assert.True(
                interrupted.State is NativeScheduledBackupFailed { Reason: "backup-execution-failed" },
                $"The interrupted copy is reported as {interrupted.State}. The operator said: {await ErrorOfAsync(running)}");
            Assert.All(
                history.Changes.Select(change => change.State).OfType<NativeScheduledBackupFailed>(),
                state => Assert.Equal("backup-execution-failed", state.Reason));
            Assert.Contains(
                history.Changes,
                change => change.State is NativeScheduledBackupCompleted && change.CreatedAt > interrupted.CreatedAt);
        }

        static string Uid(JsonNode backup) => (string)backup["metadata"]!["uid"]!;

        async Task<string?> ErrorOfAsync(JsonNode backup) =>
            (string?)(await BackupsAsync()).Single(item => Uid(item) == Uid(backup))["status"]?["error"];

        static string Name(JsonNode backup) => (string)backup["metadata"]!["name"]!;

        async Task<List<JsonNode>> BackupsAsync()
        {
            var schedule = PostgresBackupNames.scheduledBackup(subject.Archive.Location.ArchiveId);
            var list = JsonSerializer.SerializeToNode(
                await Kubernetes.CustomObjects.ListNamespacedCustomObjectAsync(
                    PostgresBackupNames.Group,
                    "v1",
                    NamespaceName,
                    "backups",
                    labelSelector: $"cnpg.io/scheduled-backup={schedule}",
                    cancellationToken: ct))!;
            return [.. list["items"]!.AsArray().Select(item => item!)];
        }

        Task<JsonNode> WaitForBackupAsync(string phase, HashSet<string> known) => WaitForAsync(
            backup => !known.Contains(Name(backup)) && (string?)backup["status"]?["phase"] == phase,
            $"No new backup is {phase}.");

        async Task<JsonNode> WaitForAsync(Func<JsonNode, bool> matches, string failure)
        {
            JsonNode? found = null;
            await TestWait.UntilAsync(
                async _ => (found = (await BackupsAsync()).FirstOrDefault(matches)) is not null,
                TimeSpan.FromMinutes(6),
                failure,
                ct,
                TimeSpan.FromSeconds(1));
            return found!;
        }

        async Task<object?> ApplyPolicyAsync() => (await subject.Backups.ApplyScheduleAsync(subject.Policy, ct)).Value;

        // vPole repeats the policy until the cluster archives and can be copied.
        Task WaitForPolicyAsync() => TestWait.UntilAsync(
            async _ => await ApplyPolicyAsync() is BackupPolicyApplied,
            StartLimit,
            "The backup policy did not become active.",
            ct,
            TimeSpan.FromSeconds(2));
    }

    /// <summary>CI publishes a step as a hash with the time since the start of the test.</summary>
    private static void Step(TestPhaseJournal journal, string name) => journal.Record(TestPhase.Action, name);

    private async Task<Subject> CreateAsync(
        int instances,
        PostgresReplicationMode mode,
        CancellationToken ct,
        TestPhaseJournal? withBackups = null)
    {
        var cluster = PostgresCluster.Create(
            PostgresTestData.TenantId,
            "postgres-stop",
            ObjectId.GenerateNewId().ToString(),
            17,
            PostgresTestData.DefaultStorageProfileId,
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(ObjectId.GenerateNewId().ToString()),
                instances,
                1,
                mode));
        var projection = new ManagedProjectionFixture(Kubernetes, cluster, NamespaceName);
        var subject = new Subject(
            cluster,
            projection,
            new PostgresResourceDeploymentMetadata(
                projection.Projection.DeploymentId,
                ObjectId.GenerateNewId().ToString(),
                projection.Projection.RuntimeCellId,
                PostgresTestData.DefaultDeploymentTargetId,
                1),
            Guid.NewGuid().ToString("N"),
            NamespaceName);
        await projection.ApplyAsync(subject.Password);
        await ApplyAppliedAsync(subject, cluster, generation: 1, ct);
        if (withBackups is not null)
            await AttachBackupsAsync(subject, withBackups, ct);
        await WaitUntilRunningAsync(subject, instances, ct);
        return subject;
    }

    /// <summary>The operator writes to a new cluster too, so a write can lose. vPole then tries again, as here.</summary>
    private static async Task AttachBackupsAsync(
        Subject subject,
        TestPhaseJournal journal,
        CancellationToken ct)
    {
        object? answer = null;
        await TestWait.UntilAsync(
            async _ =>
            {
                answer = (await subject.Backups.ApplyScheduleAsync(subject.Policy, ct)).Value;
                Step(journal, $"policy: {answer?.GetType().Name}");
                return answer is not BackupNativeWriteConflict;
            },
            TimeSpan.FromMinutes(1),
            "Each write of the backup policy lost against the operator.",
            ct,
            TimeSpan.FromSeconds(1));
        Assert.IsType<BackupPolicyPending>(answer);
    }

    private async Task ApplyAppliedAsync(
        Subject subject,
        PostgresCluster cluster,
        long generation,
        CancellationToken ct) => Assert.Equal(
        PostgresClusterApplyOutcome.Applied,
        await ApplyAsync(subject, cluster, generation, ct));

    private Task<PostgresClusterApplyOutcome> ApplyAsync(
        Subject subject,
        long generation,
        CancellationToken ct) => ApplyAsync(subject, subject.Cluster, generation, ct);

    /// <summary>A restore is an ordinary apply of the same cluster.</summary>
    private Task StartAsync(
        Subject subject,
        long generation,
        CancellationToken ct) => ApplyAppliedAsync(subject, subject.Cluster, generation, ct);

    private Task<PostgresClusterApplyOutcome> ApplyAsync(
        Subject subject,
        PostgresCluster cluster,
        long generation,
        CancellationToken ct)
    {
        var metadata = subject.Metadata;
        return Manager()
            .ApplyAsync(
                Kubernetes,
                cluster,
                subject.Projection.Credentials,
                NamespaceName,
                Target.StorageClassName,
                new KubernetesComputeConfiguration(
                    new KubernetesComputeResourceValues(100, 256),
                    new KubernetesComputeResourceValues(1000, 512),
                    ComputeArchitecture.Any,
                    [],
                    [],
                    [],
                    [],
                    [],
                    null),
                new PostgresResourceDeploymentMetadata(
                    metadata.DeploymentId,
                    metadata.IsolationScopeId,
                    metadata.RuntimeCellId,
                    metadata.DeploymentTargetId,
                    generation),
                ct);
    }

    private static IPostgresClusterDeploymentManager Manager() => new PostgresClusterDeploymentManager(
        new PostgresSettings
        {
            OperatorImage = new PostgresImageSettings { Server = "ghcr.io", Name = "cloudnative-pg/postgresql" },
        });

    private Task<PostgresClusterStopOutcome> RequestStopAsync(
        Subject subject,
        long generation,
        CancellationToken ct) => Manager()
        .StopAsync(
            Kubernetes,
            new PostgresClusterStop(subject.Cluster.Id, NamespaceName, subject.Metadata.DeploymentId, generation),
            ct);

    private async Task StopAsync(
        Subject subject,
        long generation,
        CancellationToken ct)
    {
        Assert.Equal(PostgresClusterStopOutcome.Stopped, await RequestStopAsync(subject, generation, ct));
        await WaitUntilStoppedAsync(subject, ct);
    }

    private async Task WaitUntilStoppedAsync(Subject subject, CancellationToken ct)
    {
        await WaitForStopReasonAsync(subject, Hibernated, ct);
        Assert.Empty(await PodsAsync(subject, ct));
    }

    /// <summary>The CI evidence hides messages and keeps the names of steps, so a failure names the state in steps.</summary>
    private async Task NameStateOnFailureAsync(
        TestPhaseJournal journal,
        Subject subject,
        Func<Task> scenario)
    {
        try
        {
            await scenario();
        }
        catch
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                Step(journal, $"stop: {await StopReasonAsync(subject, limit.Token) ?? "none"}");
                Step(journal, $"phase: {await PhaseAsync(subject, limit.Token) ?? "none"}");
                foreach (var pod in await PodsAsync(subject, limit.Token))
                    Step(
                        journal,
                        $"pod: {(IsReady(pod) ? "ready" : "not ready")}" +
                        (pod.Metadata.DeletionTimestamp is null ? "" : ", ends"));
            }
            catch (Exception exception)
            {
                Step(journal, $"state: {exception.GetType().Name}");
            }

            throw;
        }
    }

    private static bool IsReady(V1Pod pod) =>
        pod.Status?.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true;

    /// <summary>The whole life of a deleted cluster that cannot stop, while a session that was open before still writes.</summary>
    private async Task EndsAnOpenSessionAsync(string name, Func<Subject, TestPhaseJournal, CancellationToken, Task> end)
    {
        var journal = new TestPhaseJournal(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var ct = timeout.Token;
        using var subject = await CreateAsync(1, PostgresReplicationMode.Asynchronous, ct);
        await NameStateOnFailureAsync(
            journal,
            subject,
            async () =>
            {
                await WriteAsync(subject, "before", ct);
                await AllowClientAsync(subject, ct);
                await StartWritingAsync(subject, journal, ct);
                var enlarged = await MakeUnhealthyAsync(subject, ct);
                await CloseAsync(subject, journal, ct);
                await end(subject, journal, ct);
                await AssertSessionEndedAsync(subject, journal, 1, ct);

                await StopAfterRepairAsync(subject, journal, ct);
                await ApplyAppliedAsync(subject, enlarged, generation: 4, ct);
                await WaitUntilRunningAsync(subject, 2, ct);
                Step(journal, "restored");
                Assert.Equal(["before"], await ReadAsync(subject, ct));
                await WriteAsync(subject, "after", ct);
            });
    }

    /// <summary>
    ///     What vPole does to a deleted cluster: it asks for the stop and closes the network. Whether the network also ends
    ///     an open session depends on the cluster, so that is recorded and not asserted.
    /// </summary>
    private async Task CloseAsync(
        Subject subject,
        TestPhaseJournal journal,
        CancellationToken ct)
    {
        Assert.Equal(PostgresClusterStopOutcome.Stopped, await RequestStopAsync(subject, generation: 3, ct));
        await WaitForStopReasonAsync(subject, WaitingForHealthy, ct);
        await Kubernetes.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(Client, NamespaceName, cancellationToken: ct);
        await WaitForNewSessionsAsync(allowed: false, ct);
        Step(journal, "new sessions refused");
        var written = await WrittenAsync(subject, ct);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        Step(journal, await WrittenAsync(subject, ct) > written ? "open session writes" : "open session is silent");
        Assert.Equal(WaitingForHealthy, await StopReasonAsync(subject, ct));
    }

    /// <summary>
    ///     A pod that was not ready before says nothing about the fence, so each instance has to report it. It does that when
    ///     it begins to end PostgreSQL. With an open session the fence stays until every sign was seen, to measure them.
    /// </summary>
    private async Task FenceShortlyAsync(
        Subject subject,
        TestPhaseJournal journal,
        bool untilSessionsEnd,
        CancellationToken ct)
    {
        var primary = await PrimaryAsync(subject, ct);
        await AnnotateAsync(subject, new JsonObject { [Fence] = """["*"]""" }, ct);
        Step(journal, "fence requested");
        var seen = new HashSet<string>();
        await TestWait.UntilAsync(
            async _ =>
            {
                var complete = true;
                foreach (var pod in await PodsAsync(subject, ct))
                {
                    if (pod.Metadata.DeletionTimestamp is not null)
                        continue;
                    // The names end with the number of the instance.
                    var role = (pod.Metadata.Name == primary ? "primary " : "replica ") + pod.Metadata.Name[^1];
                    complete &= await SeesAsync(
                        $"{role} reports the fence",
                        () => ReportsFenceAsync(pod.Metadata.Name));
                    if (untilSessionsEnd)
                        complete &= await SeesAsync($"{role} is not ready", () => Task.FromResult(!IsReady(pod)));
                }

                if (!untilSessionsEnd)
                    return complete;
                var status = (await ReadClusterAsync(subject, ct))["status"];
                // Is there a sign in the cluster itself, which vPole reads anyway?
                foreach (var text in new[]
                         {
                             $"cluster phase: {status?["phase"]}",
                             $"cluster ready instances: {status?["readyInstances"]}",
                             $"cluster ready condition: {Condition(status!.Root, "Ready")?["status"]}",
                             $"cluster names the fence: {status.ToJsonString().Contains("fenc", StringComparison.OrdinalIgnoreCase)}",
                         })
                    await SeesAsync(text, () => Task.FromResult(true));
                return complete & await SeesAsync("open session ended", () => ClientEndedAsync(ct));
            },
            StopLimit,
            "The fence did not take effect.",
            ct,
            TimeSpan.FromMilliseconds(300));
        await AnnotateAsync(subject, new JsonObject { [Fence] = null }, ct);
        Step(journal, "fence lifted");
        return;

        async Task<bool> SeesAsync(string sign, Func<Task<bool>> holds)
        {
            if (seen.Contains(sign))
                return true;
            if (!await holds())
                return false;
            seen.Add(sign);
            Step(journal, sign);
            return true;
        }

        async Task<bool> ReportsFenceAsync(string pod)
        {
            try
            {
                await using var portForward = await KubernetesPortForwardSession.StartAsync(
                    Target,
                    NamespaceName,
                    $"pod/{pod}",
                    remotePort: 9187,
                    ct);
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var metrics = await http.GetStringAsync($"http://127.0.0.1:{portForward.LocalPort}/metrics", ct);
                return metrics.Split('\n').Contains("cnpg_collector_fencing_on 1");
            }
            // A pod that ends meanwhile is not asked again.
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException
                                                  or InvalidOperationException or AggregateException &&
                                              !ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    private async Task AssertSessionEndedAsync(
        Subject subject,
        TestPhaseJournal journal,
        int instances,
        CancellationToken ct)
    {
        await TestWait.UntilAsync(
            async _ => await ClientEndedAsync(ct),
            StopLimit,
            "The open session of the client did not end.",
            ct,
            TimeSpan.FromMilliseconds(500));
        Step(journal, "no open session");
        await TestWait.UntilAsync(
            async _ => (await PodsAsync(subject, ct)).Count(pod =>
                pod.Metadata.DeletionTimestamp is null && IsReady(pod)) == instances,
            StartLimit,
            "The instances did not come back.",
            ct,
            TimeSpan.FromMilliseconds(500));
        Step(journal, "ready again");
        var written = await WrittenAsync(subject, ct);
        await WaitForNewSessionsAsync(allowed: false, ct);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(written, await WrittenAsync(subject, ct));
        Assert.Equal(
            ["0"],
            await QueryAsync(
                subject,
                subject.Password,
                "SELECT count(*)::text FROM pg_stat_activity WHERE application_name = 'psql'",
                ct));
        Assert.Equal(WaitingForHealthy, await StopReasonAsync(subject, ct));
        Assert.Equal(["before"], await ReadAsync(subject, ct));
        Step(journal, "no session came back");
    }

    private async Task StopAfterRepairAsync(
        Subject subject,
        TestPhaseJournal journal,
        CancellationToken ct)
    {
        await Kubernetes.CoreV1.DeleteNamespacedResourceQuotaAsync(PodLimit, NamespaceName, cancellationToken: ct);
        Step(journal, "repaired");
        // Kubernetes tries a job that it could not start again only after a growing delay.
        await TestWait.UntilAsync(
            async _ => await StopReasonAsync(subject, ct) == Hibernated && (await PodsAsync(subject, ct)).Count == 0,
            TimeSpan.FromMinutes(15),
            "The repaired cluster did not stop by itself.",
            ct,
            TimeSpan.FromSeconds(1));
        Step(journal, "stopped");
    }

    private async Task<string?> PrimaryAsync(Subject subject, CancellationToken ct) =>
        (string?)(await ReadClusterAsync(subject, ct))["status"]?["currentPrimary"];

    /// <summary>
    ///     Opens PostgreSQL only to its own pods, to the operator and to one client. The second policy is the one that vPole
    ///     removes with a connection.
    /// </summary>
    private async Task AllowClientAsync(Subject subject, CancellationToken ct)
    {
        var cluster = new V1LabelSelector
            { MatchLabels = new Dictionary<string, string> { [ClusterLabel] = subject.Name } };
        await AllowAsync(
            "cluster",
            new V1NetworkPolicyIngressRule { FromProperty = [new V1NetworkPolicyPeer { PodSelector = cluster }] },
            new V1NetworkPolicyIngressRule { Ports = [Tcp(8000), Tcp(9187)] });
        await AllowAsync(
            Client,
            new V1NetworkPolicyIngressRule
            {
                FromProperty =
                [
                    new V1NetworkPolicyPeer
                    {
                        PodSelector = new V1LabelSelector
                        {
                            MatchLabels = new Dictionary<string, string> { ["app"] = Client },
                        },
                    },
                ],
                Ports = [Tcp(5432)],
            });
        return;

        static V1NetworkPolicyPort Tcp(int port) => new() { Protocol = "TCP", Port = port };

        Task AllowAsync(string name, params V1NetworkPolicyIngressRule[] rules) =>
            Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
                new V1NetworkPolicy
                {
                    Metadata = new V1ObjectMeta { Name = name },
                    Spec = new V1NetworkPolicySpec
                        { PodSelector = cluster, PolicyTypes = ["Ingress"], Ingress = rules },
                },
                NamespaceName,
                cancellationToken: ct);
    }

    /// <summary>One session of a client pod commits a row every half second. It leaves a file when it ends.</summary>
    private async Task StartWritingAsync(
        Subject subject,
        TestPhaseJournal journal,
        CancellationToken ct)
    {
        await QueryAsync(subject, subject.Password, "CREATE TABLE written (id int GENERATED ALWAYS AS IDENTITY)", ct);
        var image = (string)(await ReadClusterAsync(subject, ct))["spec"]!["imageName"]!;
        await Kubernetes.CoreV1.CreateNamespacedPodAsync(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = Client, Labels = new Dictionary<string, string> { ["app"] = Client },
                },
                Spec = new V1PodSpec
                {
                    RestartPolicy = "Never",
                    AutomountServiceAccountToken = false,
                    TerminationGracePeriodSeconds = 1,
                    SecurityContext = RestrictedPodSecurity.Pod(26, 26),
                    Containers =
                    [
                        new V1Container
                        {
                            Name = Client,
                            Image = image,
                            Command =
                            [
                                "sh", "-c",
                                // The network can refuse a pod that it does not know yet, and the session starts once.
                                "until pg_isready -t 2; do sleep 0.5; done; " +
                                "while echo 'INSERT INTO written DEFAULT VALUES;'; do sleep 0.5; done | psql -v ON_ERROR_STOP=1; " +
                                "touch /tmp/ended; exec sleep infinity",
                            ],
                            Env =
                            [
                                new V1EnvVar
                                {
                                    Name = "PGHOST",
                                    Value = PostgresClusterKubernetesBuilder.buildReadWriteServiceName(
                                        subject.Cluster.Id),
                                },
                                new V1EnvVar { Name = "PGUSER", Value = "postgres" },
                                new V1EnvVar { Name = "PGDATABASE", Value = "postgres" },
                                new V1EnvVar { Name = "PGPASSWORD", Value = subject.Password },
                            ],
                            SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: false),
                        },
                    ],
                },
            },
            NamespaceName,
            cancellationToken: ct);
        await TestWait.UntilAsync(
            async _ => await WrittenAsync(subject, ct) >= 3,
            StopLimit,
            "The client did not write.",
            ct,
            TimeSpan.FromSeconds(1));
        await WaitForNewSessionsAsync(allowed: true, ct);
        Step(journal, "client writes");
    }

    private async Task<int> WrittenAsync(Subject subject, CancellationToken ct) => int.Parse(
        Assert.Single(await QueryAsync(subject, subject.Password, "SELECT count(*)::text FROM written", ct)),
        CultureInfo.InvariantCulture);

    /// <summary>pg_isready opens a session of its own. One refused try can be a lost packet, so three have to agree.</summary>
    private Task WaitForNewSessionsAsync(bool allowed, CancellationToken ct)
    {
        var refused = 0;
        return TestWait.UntilAsync(
            async _ =>
            {
                var answers = await RunInClientAsync(["pg_isready", "-t", "2"], ct);
                refused = answers ? 0 : refused + 1;
                return allowed ? answers : refused == 3;
            },
            TimeSpan.FromMinutes(1),
            $"New sessions of the client were not {(allowed ? "allowed" : "refused")}.",
            ct,
            TimeSpan.FromMilliseconds(300));
    }

    private Task<bool> ClientEndedAsync(CancellationToken ct) => RunInClientAsync(["test", "-f", "/tmp/ended"], ct);

    private async Task<bool> RunInClientAsync(string[] command, CancellationToken ct) =>
        await Kubernetes.NamespacedPodExecAsync(
            Client,
            NamespaceName,
            Client,
            command,
            false,
            (
                _, stdout,
                stderr) => Task.WhenAll(stdout.CopyToAsync(Stream.Null, ct), stderr.CopyToAsync(Stream.Null, ct)),
            ct) == 0;

    private async Task DeleteStoppedAsync(
        Subject subject,
        IEnumerable<V1PersistentVolumeClaim> claims,
        CancellationToken ct)
    {
        await Manager().DeleteAsync(Kubernetes, subject.Cluster.Id, NamespaceName, ct);
        var volumes = claims.Select(claim => claim.Spec.VolumeName).ToHashSet();
        await TestWait.UntilAsync(
            async token => (await ClaimsAsync(subject, ct)).Count == 0 &&
                !(await Kubernetes.CoreV1.ListPersistentVolumeAsync(cancellationToken: token)).Items.Any(volume =>
                    volumes.Contains(volume.Metadata.Name)),
            StopLimit,
            "The volumes of the deleted cluster did not go away.",
            ct,
            TimeSpan.FromSeconds(1));
    }

    private async Task<PostgresCluster> MakeUnhealthyAsync(Subject subject, CancellationToken ct)
    {
        // The second instance cannot start, because the namespace allows only the pods that run already.
        await AllowPodsAsync(await CountPodsAsync(ct), ct);
        var enlarged = subject.Cluster.UpdateDesiredState(2, 1, PostgresReplicationMode.Asynchronous);
        await ApplyAppliedAsync(subject, enlarged, generation: 2, ct);
        // An update of a running cluster says nothing about a stop.
        Assert.Null((await ReadClusterAsync(subject, ct))["metadata"]!["annotations"]?[Hibernation]);
        await TestWait.UntilAsync(
            async _ => await PhaseAsync(subject, ct) != Healthy,
            StopLimit,
            "The cluster stayed healthy without its second instance.",
            ct);
        return enlarged;
    }

    private async Task<int> CountPodsAsync(CancellationToken ct) =>
        (await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName, cancellationToken: ct)).Items.Count(pod =>
            pod.Status?.Phase is not ("Succeeded" or "Failed"));

    private async Task AllowPodsAsync(int number, CancellationToken ct)
    {
        await Kubernetes.CoreV1.CreateNamespacedResourceQuotaAsync(
            new V1ResourceQuota
            {
                Metadata = new V1ObjectMeta { Name = PodLimit },
                Spec = new V1ResourceQuotaSpec
                {
                    Hard = new Dictionary<string, ResourceQuantity> { ["pods"] = new($"{number}") },
                },
            },
            NamespaceName,
            cancellationToken: ct);
        await TestWait.UntilAsync(
            async token => (await Kubernetes.CoreV1.ReadNamespacedResourceQuotaAsync(
                PodLimit,
                NamespaceName,
                cancellationToken: token)).Status?.Used?.ContainsKey("pods") == true,
            TimeSpan.FromMinutes(1),
            "The quota did not take effect.",
            ct);
    }

    /// <summary>What an administrator does by hand.</summary>
    private Task SetHibernationAsync(
        Subject subject,
        string value,
        CancellationToken ct) => AnnotateAsync(subject, new JsonObject { [Hibernation] = value }, ct);

    /// <summary>A key without a value is removed.</summary>
    private Task AnnotateAsync(
        Subject subject,
        JsonObject annotations,
        CancellationToken ct) => Kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
        new V1Patch(
            new JsonObject { ["metadata"] = new JsonObject { ["annotations"] = annotations } }.ToJsonString(),
            V1Patch.PatchType.MergePatch),
        PostgresBackupNames.Group,
        "v1",
        NamespaceName,
        "clusters",
        subject.Name,
        cancellationToken: ct);

    private async Task<JsonNode> ReadClusterAsync(Subject subject, CancellationToken ct) =>
        JsonSerializer.SerializeToNode(
            await Kubernetes.CustomObjects.GetNamespacedCustomObjectAsync(
                PostgresBackupNames.Group,
                "v1",
                NamespaceName,
                "clusters",
                subject.Name,
                cancellationToken: ct))!;

    private async Task<string?> PhaseAsync(Subject subject, CancellationToken ct) =>
        (string?)(await ReadClusterAsync(subject, ct))["status"]?["phase"];

    private async Task<string?> StopReasonAsync(Subject subject, CancellationToken ct) =>
        (string?)Condition(await ReadClusterAsync(subject, ct), Hibernation)?["reason"];

    private static JsonNode? Condition(JsonNode cluster, string type) => cluster["status"]?["conditions"]
        ?.AsArray()
        .FirstOrDefault(condition => (string?)condition?["type"] == type);

    private Task WaitForStopReasonAsync(
        Subject subject,
        string? reason,
        CancellationToken ct) => TestWait.UntilAsync(
        async _ => await StopReasonAsync(subject, ct) == reason,
        StopLimit,
        $"The hibernation condition did not become '{reason ?? "absent"}'.",
        ct,
        TimeSpan.FromMilliseconds(500));

    /// <summary>
    ///     The status of the cluster keeps its last numbers while the cluster is stopped, so the pods have to be ready too.
    /// </summary>
    private Task WaitUntilRunningAsync(
        Subject subject,
        int instances,
        CancellationToken ct) => TestWait.UntilAsync(
        async _ =>
        {
            var ready = (await PodsAsync(subject, ct)).Count(pod => pod.Metadata.DeletionTimestamp is null &&
                pod.Metadata.Labels.TryGetValue("cnpg.io/podRole", out var role) && role == "instance" &&
                pod.Status?.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true);
            return ready == instances && await PhaseAsync(subject, ct) == Healthy;
        },
        StartLimit,
        $"The cluster did not get {instances} ready instances.",
        ct,
        TimeSpan.FromMilliseconds(500));

    private static async Task AssertStaysAsync(
        Func<Task<bool>> holds,
        TimeSpan period,
        CancellationToken ct)
    {
        for (var second = 0; second < period.TotalSeconds; second++)
        {
            Assert.True(await holds());
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    /// <summary>The pods of the cluster, without those of finished jobs.</summary>
    private async Task<List<V1Pod>> PodsAsync(Subject subject, CancellationToken ct) =>
    [
        .. (await Kubernetes.CoreV1.ListNamespacedPodAsync(
            NamespaceName,
            labelSelector: $"{ClusterLabel}={subject.Name}",
            cancellationToken: ct)).Items.Where(pod => pod.Status?.Phase is not ("Succeeded" or "Failed")),
    ];

    private async Task<IList<V1PersistentVolumeClaim>> ClaimsAsync(Subject subject, CancellationToken ct) =>
        (await Kubernetes.CoreV1.ListNamespacedPersistentVolumeClaimAsync(
            NamespaceName,
            labelSelector: $"{ClusterLabel}={subject.Name}",
            cancellationToken: ct)).Items;

    private static IEnumerable<string> Uids(IEnumerable<V1PersistentVolumeClaim> claims) =>
        claims.Select(claim => claim.Metadata.Uid).Order(StringComparer.Ordinal);

    private Task<V1Service> ServiceAsync(Subject subject, CancellationToken ct) =>
        Kubernetes.CoreV1.ReadNamespacedServiceAsync(
            PostgresClusterKubernetesBuilder.buildReadWriteServiceName(subject.Cluster.Id),
            NamespaceName,
            cancellationToken: ct);

    private Task WriteAsync(
        Subject subject,
        string value,
        CancellationToken ct) => QueryAsync(
        subject,
        subject.Password,
        $"""
         CREATE TABLE IF NOT EXISTS marker (id int GENERATED ALWAYS AS IDENTITY, value text PRIMARY KEY);
         INSERT INTO marker (value) VALUES ('{value}');
         SELECT value FROM marker;
         """,
        ct);

    private Task<List<string>> ReadAsync(Subject subject, CancellationToken ct) => QueryAsync(
        subject,
        subject.Password,
        "SELECT value FROM marker ORDER BY id",
        ct);

    private async Task AssertRefusedPasswordAsync(Subject subject, CancellationToken ct)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(() => QueryAsync(
            subject,
            "not-the-password",
            "SELECT 'connected'",
            ct));
        Assert.Equal(PostgresErrorCodes.InvalidPassword, refused.SqlState);
    }

    /// <summary>
    ///     Asks through the read-write service. Only the connection is tried again. A statement is not, because a second
    ///     attempt would hide that a synchronous cluster cannot commit. For the same reason a timeout sends no cancellation:
    ///     PostgreSQL answers it with success, although no standby confirmed the commit.
    /// </summary>
    private async Task<List<string>> QueryAsync(
        Subject subject,
        string password,
        string sql,
        CancellationToken ct)
    {
        for (var attempt = 1;; attempt++)
        {
            await using var portForward = await KubernetesPortForwardSession.StartAsync(
                Target,
                NamespaceName,
                $"service/{PostgresClusterKubernetesBuilder.buildReadWriteServiceName(subject.Cluster.Id)}",
                remotePort: 5432,
                ct);
            await using var connection = new NpgsqlConnection(
                $"Host=127.0.0.1;Port={portForward.LocalPort};Database=postgres;Username=postgres;" +
                $"Password={password};SSL Mode=Disable;Pooling=false;Timeout=5;" +
                "Command Timeout=120;Cancellation Timeout=-1");
            try
            {
                await connection.OpenAsync(ct);
            }
            // The operator sets the password of a new cluster a moment after its pod is ready.
            catch (Exception exception) when (attempt < 30 && password == subject.Password &&
                                              exception is NpgsqlException or TimeoutException)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                continue;
            }

            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var values = new List<string>();
            while (await reader.ReadAsync(ct))
                values.Add(reader.GetString(0));
            return values;
        }
    }

    /// <summary>An S3 server that keeps its data as long as its pod.</summary>
    private async Task CreateStorageAsync(CancellationToken ct)
    {
        var access = Guid.NewGuid().ToString("N");
        var secret = Guid.NewGuid().ToString("N");
        var labels = new Dictionary<string, string> { ["app"] = StorageServer };
        await Kubernetes.CoreV1.CreateNamespacedSecretAsync(
            new V1Secret
            {
                Metadata = new V1ObjectMeta { Name = StorageSecret },
                StringData = new Dictionary<string, string> { ["access"] = access, ["secret"] = secret },
            },
            NamespaceName,
            cancellationToken: ct);
        await Kubernetes.CoreV1.CreateNamespacedPodAsync(
            new V1Pod
            {
                Metadata = new V1ObjectMeta { Name = StorageServer, Labels = labels },
                Spec = new V1PodSpec
                {
                    AutomountServiceAccountToken = false,
                    SecurityContext = RestrictedPodSecurity.Pod(10001, 10001),
                    Containers =
                    [
                        new V1Container
                        {
                            Name = StorageServer,
                            Image = "ghcr.io/rustfs/rustfs:1.0.5",
                            Args = ["/data"],
                            Env =
                            [
                                FromSecret("RUSTFS_ACCESS_KEY", "access"),
                                FromSecret("RUSTFS_SECRET_KEY", "secret"),
                                new V1EnvVar { Name = "RUSTFS_ADDRESS", Value = $":{StoragePort}" },
                                new V1EnvVar { Name = "RUSTFS_CONSOLE_ENABLE", Value = "false" },
                            ],
                            SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: false),
                            // A port forward ends at the first connection that the server does not accept yet.
                            ReadinessProbe = new V1Probe
                            {
                                TcpSocket = new V1TCPSocketAction { Port = StoragePort },
                                PeriodSeconds = 2,
                            },
                            VolumeMounts = [new V1VolumeMount { Name = "data", MountPath = "/data" }],
                        },
                    ],
                    Volumes = [new V1Volume { Name = "data", EmptyDir = new V1EmptyDirVolumeSource() }],
                },
            },
            NamespaceName,
            cancellationToken: ct);
        await Kubernetes.CoreV1.CreateNamespacedServiceAsync(
            new V1Service
            {
                Metadata = new V1ObjectMeta { Name = StorageServer },
                Spec = new V1ServiceSpec
                {
                    Selector = labels,
                    Ports = [new V1ServicePort { Port = StoragePort, TargetPort = StoragePort }],
                },
            },
            NamespaceName,
            cancellationToken: ct);
        await TestWait.UntilAsync(
            async token =>
                (await Kubernetes.CoreV1.ReadNamespacedPodAsync(StorageServer, NamespaceName, cancellationToken: token))
                .Status?.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true,
            TimeSpan.FromMinutes(5),
            "The S3 server did not start.",
            ct,
            TimeSpan.FromSeconds(1));
        await using var forward = await KubernetesPortForwardSession.StartAsync(
            Target,
            NamespaceName,
            $"service/{StorageServer}",
            StoragePort,
            ct);
        using var client = new AmazonS3Client(
            new BasicAWSCredentials(access, secret),
            new AmazonS3Config
            {
                ServiceURL = $"http://127.0.0.1:{forward.LocalPort}",
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
            });
        await TestWait.UntilAsync(
            async token =>
            {
                try
                {
                    await client.PutBucketAsync(new PutBucketRequest { BucketName = StorageBucket }, token);
                    return true;
                }
                catch (Exception error) when (error is HttpRequestException or AmazonS3Exception
                                              {
                                                  StatusCode: >= HttpStatusCode.InternalServerError,
                                              })
                {
                    return false;
                }
            },
            TimeSpan.FromMinutes(1),
            "The S3 server did not create a bucket.",
            ct,
            TimeSpan.FromSeconds(1));
        return;

        static V1EnvVar FromSecret(string name, string key) => new()
        {
            Name = name,
            ValueFrom = new V1EnvVarSource
            {
                SecretKeyRef = new V1SecretKeySelector { Name = StorageSecret, Key = key },
            },
        };
    }

    private sealed class Subject(
        PostgresCluster cluster,
        ManagedProjectionFixture projection,
        PostgresResourceDeploymentMetadata metadata,
        string password,
        string kubernetesNamespace
    ) : IDisposable
    {
        public PostgresCluster Cluster => cluster;
        public ManagedProjectionFixture Projection => projection;
        public PostgresResourceDeploymentMetadata Metadata => metadata;
        public string Password => password;
        public string Name { get; } = PostgresClusterKubernetesBuilder.buildResourceName(cluster.Id);

        public BackupArchiveContext Archive { get; } = new(
            new BackupArchiveLocation(
                ObjectId.GenerateNewId().ToString(),
                "origin",
                new BackupObjectStorageLocation($"http://{StorageServer}:{StoragePort}", StorageBucket, "")),
            new BackupSourceIdentity(cluster.TenantId, "pole/postgresql", cluster.Id),
            new BackupServiceSnapshot("17", cluster.Spec.Storage, cluster.Spec.Instances, 1),
            new BackupSourcePlacement(
                cluster.ResourceGroupId,
                metadata.IsolationScopeId,
                metadata.DeploymentTargetId,
                metadata.RuntimeCellId,
                kubernetesNamespace,
                metadata.DeploymentId));

        public IBackupProvider Backups { get; } = new PostgresBackupProvider(projection.Clients, null!, null!, null!);

        public ApplyBackupScheduleRequest Policy =>
            new(
                "policy",
                Archive,
                new ConfigureBackupPolicy(
                    new BackupSchedule("* * * * *", false, 1),
                    new BackupCredentialProjection(StorageSecret, "access", "secret")),
                1,
                new UnconfirmedBackupArchiveDrain());

        public void Dispose() => projection.Dispose();
    }
}
