// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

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
///     Shows what the hibernation of CloudNativePG does to a cluster that vPole created: its pods go away, its volumes
///     stay, and the same cluster comes back. How long a step takes is recorded and not asserted.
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

        await StopAsync(subject, ct);
        Step(journal, "stopped");
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        // An apply keeps an annotation that vPole does not own, so a restore has to write "off".
        await ApplyAsync(subject, subject.Cluster, generation: 2, ct);
        var applied = await ReadClusterAsync(subject, ct);
        Assert.Equal("2", (string?)applied["metadata"]!["labels"]![PoleMetadataKeys.DeploymentGeneration]);
        Assert.Equal("on", (string?)applied["metadata"]!["annotations"]![Hibernation]);
        await AssertStaysAsync(
            async () => await StopReasonAsync(subject, ct) == Hibernated && (await PodsAsync(subject, ct)).Count == 0,
            TimeSpan.FromSeconds(20),
            ct);

        Step(journal, "start requested");
        await SetHibernationAsync(subject, "off", ct);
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

        await StopAsync(subject, ct);
        await DeleteStoppedAsync(subject, [claim], ct);
        Step(journal, "erased");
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

        await StopAsync(subject, ct);
        Step(journal, "stopped");
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        Step(journal, "start requested");
        await SetHibernationAsync(subject, "off", ct);
        await WaitUntilRunningAsync(subject, 3, ct);
        Step(journal, "started");
        Assert.Equal(["before"], await ReadAsync(subject, ct));
        await WriteAsync(subject, "after", ct);
        Step(journal, "committed");
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        // The operator removes the primary first and the others one after the other.
        await SetHibernationAsync(subject, "on", ct);
        await TestWait.UntilAsync(
            async _ => (await PodsAsync(subject, ct)).Any(pod => pod.Metadata.DeletionTimestamp is not null),
            StopLimit,
            "The operator did not begin to stop the cluster.",
            ct);
        Assert.Contains(await PodsAsync(subject, ct), pod => pod.Metadata.DeletionTimestamp is null);
        await SetHibernationAsync(subject, "off", ct);
        Step(journal, "stop interrupted");
        await WaitUntilRunningAsync(subject, 3, ct);
        Step(journal, "started after the interruption");
        Assert.Equal(["before", "after"], await ReadAsync(subject, ct));
        await WriteAsync(subject, "last", ct);
        Assert.Equal(["before", "after", "last"], await ReadAsync(subject, ct));
        Assert.Equal(Uids(claims), Uids(await ClaimsAsync(subject, ct)));

        await StopAsync(subject, ct);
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

        // The second instance cannot start, because the namespace allows only the pod that runs already.
        const string quota = "one-pod";
        await Kubernetes.CoreV1.CreateNamespacedResourceQuotaAsync(
            new V1ResourceQuota
            {
                Metadata = new V1ObjectMeta { Name = quota },
                Spec = new V1ResourceQuotaSpec
                {
                    Hard = new Dictionary<string, ResourceQuantity> { ["pods"] = new("1") },
                },
            },
            NamespaceName,
            cancellationToken: ct);
        await TestWait.UntilAsync(
            async token => (await Kubernetes.CoreV1.ReadNamespacedResourceQuotaAsync(
                quota,
                NamespaceName,
                cancellationToken: token)).Status?.Used?.ContainsKey("pods") == true,
            TimeSpan.FromMinutes(1),
            "The quota did not take effect.",
            ct);
        await ApplyAsync(
            subject,
            subject.Cluster.UpdateDesiredState(2, 1, PostgresReplicationMode.Asynchronous),
            generation: 2,
            ct);
        await TestWait.UntilAsync(
            async _ => await PhaseAsync(subject, ct) != Healthy,
            StopLimit,
            "The cluster stayed healthy without its second instance.",
            ct);
        Step(journal, "unhealthy");

        await SetHibernationAsync(subject, "on", ct);
        await WaitForStopReasonAsync(subject, WaitingForHealthy, ct);
        await AssertStaysAsync(RunsUnchangedAsync, TimeSpan.FromSeconds(20), ct);
        Assert.Equal(["before"], await ReadAsync(subject, ct));

        await SetHibernationAsync(subject, "off", ct);
        await WaitForStopReasonAsync(subject, null, ct);
        await AssertStaysAsync(RunsUnchangedAsync, TimeSpan.FromSeconds(10), ct);

        await SetHibernationAsync(subject, "on", ct);
        await WaitForStopReasonAsync(subject, WaitingForHealthy, ct);
        await Kubernetes.CoreV1.DeleteNamespacedResourceQuotaAsync(quota, NamespaceName, cancellationToken: ct);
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

    [KubernetesFact("cnpg", "cert-manager")]
    public async Task Scheduled_backups_fail_while_stopped_and_return_after_a_pause()
    {
        var journal = new TestPhaseJournal(nameof(Scheduled_backups_fail_while_stopped_and_return_after_a_pause));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        var ct = timeout.Token;
        await CreateStorageAsync(ct);
        using var subject = await CreateAsync(1, PostgresReplicationMode.Asynchronous, ct, withBackups: true);
        await WriteAsync(subject, "before", ct);
        // Without a new segment PostgreSQL archives only after some minutes.
        await QueryAsync(subject, subject.Password, "SELECT pg_switch_wal()::text", ct);
        await TestWait.UntilAsync(
            async _ => Condition(await ReadClusterAsync(subject, ct), "ContinuousArchiving") is { } archiving &&
                (string?)archiving["status"] == "True",
            StartLimit,
            "The cluster did not archive.",
            ct,
            TimeSpan.FromSeconds(1));
        var uid = (string)(await ReadClusterAsync(subject, ct))["metadata"]!["uid"]!;
        await Kubernetes.CustomObjects.CreateNamespacedCustomObjectAsync(
            PostgresBackupManifests.schedule(subject.Archive, new BackupSchedule("* * * * *", false, 1), uid),
            PostgresBackupNames.Group,
            "v1",
            NamespaceName,
            "scheduledbackups",
            cancellationToken: ct);
        var first = await WaitForBackupAsync("completed", []);
        Step(journal, "first backup");

        await StopAsync(subject, ct);
        // A backup that already ran when the pod stopped can fail for another reason.
        var whenStopped = (await BackupsAsync()).Select(Name).ToHashSet();
        var failed = await WaitForBackupAsync("failed", whenStopped);
        Assert.Contains("hibernated", (string?)failed["status"]!["error"], StringComparison.Ordinal);
        Step(journal, "failed backup");

        await SuspendAsync(true);
        // The operator can still finish a pass that it began before the change.
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        var whenSuspended = (await BackupsAsync()).Select(Name).ToHashSet();
        await AssertStaysAsync(
            async () => (await BackupsAsync()).All(backup => whenSuspended.Contains(Name(backup))),
            TimeSpan.FromSeconds(75),
            ct);

        await SetHibernationAsync(subject, "off", ct);
        await WaitUntilRunningAsync(subject, 1, ct);
        Assert.Equal(["before"], await ReadAsync(subject, ct));
        await SuspendAsync(false);
        Step(journal, "resumed");
        await WaitForBackupAsync("completed", whenSuspended);
        Step(journal, "backup after the start");
        Assert.Contains(
            await BackupsAsync(),
            backup => Name(backup) == Name(first) && (string?)backup["status"]?["phase"] == "completed");
        return;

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

        async Task<JsonNode> WaitForBackupAsync(string phase, HashSet<string> known)
        {
            JsonNode? found = null;
            await TestWait.UntilAsync(
                async _ => (found = (await BackupsAsync()).FirstOrDefault(backup =>
                    !known.Contains(Name(backup)) && (string?)backup["status"]?["phase"] == phase)) is not null,
                TimeSpan.FromMinutes(6),
                $"No new backup is {phase}.",
                ct,
                TimeSpan.FromSeconds(1));
            return found!;
        }

        Task SuspendAsync(bool suspend) => Kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
            new V1Patch(new { spec = new { suspend } }, V1Patch.PatchType.MergePatch),
            PostgresBackupNames.Group,
            "v1",
            NamespaceName,
            "scheduledbackups",
            PostgresBackupNames.scheduledBackup(subject.Archive.Location.ArchiveId),
            cancellationToken: ct);
    }

    /// <summary>CI publishes a step as a hash with the time since the start of the test.</summary>
    private static void Step(TestPhaseJournal journal, string name) => journal.Record(TestPhase.Action, name);

    private async Task<Subject> CreateAsync(
        int instances,
        PostgresReplicationMode mode,
        CancellationToken ct,
        bool withBackups = false)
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
        if (withBackups)
            await Kubernetes.CustomObjects.CreateNamespacedCustomObjectAsync(
                PostgresBackupManifests.store(
                    subject.Archive,
                    new BackupCredentialProjection(StorageSecret, "access", "secret"),
                    FSharpOption<int>.None),
                PostgresBackupNames.StorageGroup,
                "v1",
                NamespaceName,
                "objectstores",
                cancellationToken: ct);
        await ApplyAsync(subject, cluster, generation: 1, ct);
        if (withBackups)
            await PatchClusterAsync(
                subject,
                new JsonObject
                {
                    ["spec"] = new JsonObject
                    {
                        ["plugins"] = new JsonArray(PostgresBackupManifests.walPlugin(subject.Archive)),
                    },
                },
                ct);
        await WaitUntilRunningAsync(subject, instances, ct);
        return subject;
    }

    private Task ApplyAsync(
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

    private async Task StopAsync(Subject subject, CancellationToken ct)
    {
        await SetHibernationAsync(subject, "on", ct);
        await WaitForStopReasonAsync(subject, Hibernated, ct);
        Assert.Empty(await PodsAsync(subject, ct));
    }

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

    private Task SetHibernationAsync(
        Subject subject,
        string value,
        CancellationToken ct) => PatchClusterAsync(
        subject,
        new JsonObject
        {
            ["metadata"] = new JsonObject { ["annotations"] = new JsonObject { [Hibernation] = value } },
        },
        ct);

    private Task PatchClusterAsync(
        Subject subject,
        JsonObject patch,
        CancellationToken ct) => Kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
        new V1Patch(patch.ToJsonString(), V1Patch.PatchType.MergePatch),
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

        public void Dispose() => projection.Dispose();
    }
}
