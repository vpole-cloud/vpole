// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Postgres.Tests;

/// <summary>
/// The native CloudNativePG objects, readiness checks and verification probe of a managed database,
/// against a stateful Kubernetes API. The operator's work is stated explicitly by each test.
/// </summary>
public sealed class PostgresManagedDatabaseKubernetesTests : IDisposable
{
    private const string Namespace = "pg-physical-namespace";
    private const string Cnpg = "postgresql.cnpg.io/v1";
    private const string ClusterUid = "cluster-uid";

    private static readonly FSharpFunc<CancellationToken, Task<bool>> Current
        = FSharpFunc<CancellationToken, Task<bool>>.FromConverter(_ => Task.FromResult(true));

    private static readonly FSharpFunc<CancellationToken, Task<bool>> Superseded
        = FSharpFunc<CancellationToken, Task<bool>>.FromConverter(_ => Task.FromResult(false));

    private readonly FakeKubernetesApi _api = new FakeKubernetesApi().AddNamespace(Namespace)
        .RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster")
        .RegisterCustomResource("postgresql.cnpg.io", "v1", "databases", "Database")
        .RegisterCustomResource("postgresql.cnpg.io", "v1", "databaseroles", "DatabaseRole")
        .RegisterCustomResource("postgresql.cnpg.io", "v1", "failoverquorums", "FailoverQuorum");

    private readonly k8s.Kubernetes _client;
    private readonly PostgresManagedDatabaseNative _native = new();
    private readonly PostgresManagedDatabase _claim = Claim();

    public PostgresManagedDatabaseKubernetesTests() => _client = _api.CreateClient();

    public void Dispose() => _client.Dispose();

    private IEnumerable<FakeKubernetesRequest> Writes =>
        _api.Requests.Where(request => request.Verb is not ("get" or "list" or "watch"));

    [Fact]
    public async Task Native_objects_are_created_then_replaced_with_their_server_identity_and_left_alone_when_current()
    {
        var desired = PostgresManagedDatabaseManifests.database(_claim, ClusterUid);
        Assert.True(await _native.ApplyCustomAsync(_client, _claim, "databases", desired, Current, default));
        var creation = Assert.Single(Writes);
        Assert.True(creation.Is("create", "databases"));
        Assert.Equal(Name(_claim), creation.Json!["metadata"]!["name"]!.GetValue<string>());

        Assert.True(await _native.ApplyCustomAsync(_client, _claim, "databases", desired, Current, default));
        Assert.Single(Writes);

        var created = Database()!;
        _api.Modify(
            Cnpg,
            "databases",
            Namespace,
            Name(_claim),
            item => item["metadata"]!["finalizers"] = new JsonArray("cnpg.io/deleteDatabase"));
        var next = WithRevision(_claim, 2);
        Assert.True(
            await _native.ApplyCustomAsync(
                _client,
                next,
                "databases",
                PostgresManagedDatabaseManifests.database(next, ClusterUid),
                Current,
                default));

        Assert.True(Writes.Last().Is("update", "databases", Name(_claim)));
        var replaced = Database()!;
        Assert.Equal(created["metadata"]!["uid"]!.GetValue<string>(), replaced["metadata"]!["uid"]!.GetValue<string>());
        Assert.Equal("cnpg.io/deleteDatabase", replaced["metadata"]!["finalizers"]![0]!.GetValue<string>());
        Assert.Equal(
            "2",
            replaced["metadata"]!["annotations"]![PostgresManagedDatabaseManifests.RevisionAnnotation]!
                .GetValue<string>());
    }

    [Fact]
    public async Task Native_writes_refuse_foreign_newer_terminating_and_superseded_objects()
    {
        var desired = PostgresManagedDatabaseManifests.database(_claim, ClusterUid);
        Assert.False(await _native.ApplyCustomAsync(_client, _claim, "databases", desired, Superseded, default));
        _api.Fail(request => request.Is("create", "databases"), HttpStatusCode.Conflict);
        Assert.False(await _native.ApplyCustomAsync(_client, _claim, "databases", desired, Current, default));
        Assert.Null(Database());

        SeedDatabase(_claim, item => item["metadata"]!["labels"]!["vpole.cloud/tenant-id"] = Id());
        await AssertRefusedAsync();

        _api.Modify(
            Cnpg,
            "databases",
            Namespace,
            Name(_claim),
            item =>
            {
                item["metadata"]!["labels"]!["vpole.cloud/tenant-id"] = _claim.TenantId;
                item["metadata"]!["annotations"]![PostgresManagedDatabaseManifests.RevisionAnnotation] = "5";
            });
        await AssertRefusedAsync();

        _api.Modify(
            Cnpg,
            "databases",
            Namespace,
            Name(_claim),
            item =>
            {
                item["metadata"]!["annotations"]![PostgresManagedDatabaseManifests.RevisionAnnotation] = "1";
                item["metadata"]!["finalizers"] = new JsonArray("cnpg.io/deleteDatabase");
                item["spec"]!["owner"] = "drifted";
            });
        await _client.CustomObjects.DeleteNamespacedCustomObjectAsync(
            "postgresql.cnpg.io",
            "v1",
            Namespace,
            "databases",
            Name(_claim));
        await AssertRefusedAsync();
        return;

        async Task AssertRefusedAsync()
        {
            var writes = Writes.Count();
            Assert.False(await _native.ApplyCustomAsync(_client, _claim, "databases", desired, Current, default));
            Assert.Equal(writes, Writes.Count());
        }
    }

    [Fact]
    public async Task Native_deletion_is_fenced_by_identity_and_completes_only_after_the_operator_finalizes()
    {
        SeedDatabase(_claim, item => item["metadata"]!["finalizers"] = new JsonArray("cnpg.io/deleteDatabase"));
        var stored = Database()!;

        Assert.False(await _native.DeleteCustomAsync(_client, _claim, "databases", default));
        var deletion = Assert.Single(Writes);
        Assert.True(deletion.Is("delete", "databases", Name(_claim)));
        Assert.Equal(
            stored["metadata"]!["uid"]!.GetValue<string>(),
            deletion.Json!["preconditions"]!["uid"]!.GetValue<string>());
        Assert.Equal(
            stored["metadata"]!["resourceVersion"]!.GetValue<string>(),
            deletion.Json!["preconditions"]!["resourceVersion"]!.GetValue<string>());

        Assert.False(await _native.DeleteCustomAsync(_client, _claim, "databases", default));
        Assert.Single(Writes);

        _api.Modify(
            Cnpg,
            "databases",
            Namespace,
            Name(_claim),
            item => item["metadata"]!["finalizers"] = new JsonArray());
        Assert.Null(Database());
        Assert.True(await _native.DeleteCustomAsync(_client, _claim, "databases", default));

        SeedDatabase(_claim, item => item["metadata"]!["labels"]![PostgresManagedDatabaseManifests.ClaimLabel] = Id());
        Assert.False(await _native.DeleteCustomAsync(_client, _claim, "databases", default));
        Assert.NotNull(Database());
        Assert.Single(Writes);
    }

    [Fact]
    public async Task Source_egress_reaches_only_the_cluster_and_is_removed_from_every_namespace_it_used()
    {
        var source = Placement(_claim) with
        {
            DeploymentId = Id(), RuntimeCellId = Id(), KubernetesNamespace = "source-cell",
        };
        var name = PostgresManagedDatabaseManifests.egressPolicyName(_claim);
        _api.AddNamespace("source-cell").AddNamespace("former-source-cell").AddNamespace("foreign");
        foreach (var ns in new[] { "former-source-cell", "source-cell" })
            Assert.True(
                await _native.ApplyPolicyAsync(
                    _client,
                    _claim,
                    PostgresManagedDatabaseManifests.egressPolicy(_claim, source with { KubernetesNamespace = ns }),
                    Current,
                    default));

        var policy = _api.Get<V1NetworkPolicy>("source-cell", name)!;
        Assert.Equal(["Egress"], policy.Spec.PolicyTypes);
        Assert.Equal(source.DeploymentId, policy.Spec.PodSelector.MatchLabels["vpole.cloud/resource-deployment-id"]);
        var rule = Assert.Single(policy.Spec.Egress);
        Assert.Equal("5432", Assert.Single(rule.Ports).Port.Value);
        var cluster = Assert.Single(rule.To);
        Assert.Equal(Namespace, cluster.NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"]);
        Assert.Equal(_claim.Target.DeploymentId, cluster.PodSelector.MatchLabels["vpole.cloud/resource-deployment-id"]);

        Assert.True(await _native.DeleteEgressPoliciesAsync(_client, _claim, default));
        Assert.Empty(_api.List<V1NetworkPolicy>());

        var foreign = PostgresManagedDatabaseManifests.egressPolicy(
            _claim,
            source with { KubernetesNamespace = "foreign" });
        foreign.Metadata.Labels = new Dictionary<string, string>(foreign.Metadata.Labels)
            { ["vpole.cloud/tenant-id"] = Id() };
        _api.Seed(foreign);
        Assert.False(await _native.DeleteEgressPoliciesAsync(_client, _claim, default));
        Assert.NotNull(_api.Get<V1NetworkPolicy>("foreign", name));
    }

    [Fact]
    public async Task Cluster_identity_requires_a_synchronous_quorum_and_ready_instances_on_distinct_nodes()
    {
        var cluster = HighlyAvailable(_claim);
        SeedReadyCluster(_claim);

        var identity = Assert.IsType<FSharpOption<Tuple<string, long, string>>>(
                await _native.ReadReadyClusterUidAsync(_client, _claim, cluster, default))
            .Value;
        Assert.Equal(ClusterUid, identity.Item1);
        Assert.Equal(1, identity.Item2);
        var pods = _api.List<V1Pod>(Namespace)
            .Select(pod => $"{pod.Metadata.Uid}@{pod.Spec.NodeName}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            $"{ClusterName(_claim)}-1|{ClusterName(_claim)}-2,{ClusterName(_claim)}-3|{string.Join(',', pods)}",
            identity.Item3);

        _api.Modify("v1", "pods", Namespace, $"{ClusterName(_claim)}-3", pod => pod["spec"]!["nodeName"] = "node-2");
        Assert.Null(await _native.ReadReadyClusterUidAsync(_client, _claim, cluster, default));
        _api.Modify("v1", "pods", Namespace, $"{ClusterName(_claim)}-3", pod => pod["spec"]!["nodeName"] = "node-3");
        Assert.NotNull(await _native.ReadReadyClusterUidAsync(_client, _claim, cluster, default));

        _api.Modify(
            Cnpg,
            "failoverquorums",
            Namespace,
            ClusterName(_claim),
            quorum => quorum["status"]!["primary"] = $"{ClusterName(_claim)}-2");
        Assert.Null(await _native.ReadReadyClusterUidAsync(_client, _claim, cluster, default));
        _api.Modify(
            Cnpg,
            "failoverquorums",
            Namespace,
            ClusterName(_claim),
            quorum => quorum["status"]!["primary"] = $"{ClusterName(_claim)}-1");

        _api.Modify(
            Cnpg,
            "clusters",
            Namespace,
            ClusterName(_claim),
            item => item["spec"]!["postgresql"]!["synchronous"]!["dataDurability"] = "preferred");
        Assert.Null(await _native.ReadReadyClusterUidAsync(_client, _claim, cluster, default));
    }

    [Fact]
    public async Task Probe_runs_one_job_for_the_current_credential_and_closes_its_access_after_success()
    {
        var probe = new PostgresManagedDatabaseProbe(_native, Settings());
        var cluster = HighlyAvailable(_claim);
        var projection = new SecretProjectionReference(Id(), "managed-login", 4);

        Assert.False(await Verify(probe, cluster, projection, "41"));
        var policy = _api.Get<V1NetworkPolicy>(Namespace, PostgresManagedDatabaseProbeManifests.policyName(_claim))!;
        var job = _api.Get<V1Job>(Namespace, PostgresManagedDatabaseProbeManifests.name(_claim))!;
        Assert.EndsWith(":4:41", job.Metadata.Annotations[PostgresManagedDatabaseProbeManifests.TokenAnnotation]);
        Assert.All(
            Assert.Single(Assert.Single(policy.Spec.Ingress).FromProperty).PodSelector.MatchLabels,
            pair => Assert.Equal(pair.Value, job.Spec.Template.Metadata.Labels[pair.Key]));
        Assert.Equal("OnFailure", job.Spec.Template.Spec.RestartPolicy);
        Assert.Equal(3, job.Spec.BackoffLimit);
        Assert.Equal(180, job.Spec.ActiveDeadlineSeconds);

        Assert.False(await Verify(probe, cluster, projection, "41"));
        Assert.Single(Writes, request => request.Is("create", "jobs"));

        _api.Modify(
            "batch/v1",
            "jobs",
            Namespace,
            job.Metadata.Name,
            item => item["status"] = new JsonObject { ["succeeded"] = 1 });
        Assert.True(await Verify(probe, cluster, projection, "41"));
        Assert.Null(_api.Get<V1NetworkPolicy>(Namespace, PostgresManagedDatabaseProbeManifests.policyName(_claim)));
    }

    public static TheoryData<string> FailedJobStatuses =>
    [
        """{"failed":1}""",
        """{"conditions":[{"type":"Failed","status":"True","reason":"DeadlineExceeded"}]}""",
    ];

    [Theory]
    [MemberData(nameof(FailedJobStatuses))]
    public async Task Probe_for_an_older_credential_or_a_failed_run_is_deleted_and_started_again(string failedStatus)
    {
        var probe = new PostgresManagedDatabaseProbe(_native, Settings());
        var cluster = HighlyAvailable(_claim);
        var projection = new SecretProjectionReference(Id(), "managed-login", 4);
        var name = PostgresManagedDatabaseProbeManifests.name(_claim);
        Assert.False(await Verify(probe, cluster, projection, "41"));
        var first = _api.Get<V1Job>(Namespace, name)!;
        _api.Modify("batch/v1", "jobs", Namespace, name, item => item["status"] = new JsonObject { ["succeeded"] = 1 });

        Assert.False(await Verify(probe, cluster, projection, "42"));
        var deletion = Assert.Single(Writes, request => request.Is("delete", "jobs", name));
        Assert.Equal("Foreground", deletion.Json!["propagationPolicy"]!.GetValue<string>());
        Assert.Equal(first.Metadata.Uid, deletion.Json!["preconditions"]!["uid"]!.GetValue<string>());
        Assert.Null(_api.Get<V1Job>(Namespace, name));

        Assert.False(await Verify(probe, cluster, projection, "42"));
        var second = _api.Get<V1Job>(Namespace, name)!;
        Assert.EndsWith(":4:42", second.Metadata.Annotations[PostgresManagedDatabaseProbeManifests.TokenAnnotation]);

        _api.Modify("batch/v1", "jobs", Namespace, name, item => item["status"] = JsonNode.Parse(failedStatus));
        Assert.False(await Verify(probe, cluster, projection, "42"));
        Assert.Null(_api.Get<V1Job>(Namespace, name));
        Assert.Equal(2, Writes.Count(request => request.Is("delete", "jobs", name)));
    }

    private Task<bool> Verify(
        PostgresManagedDatabaseProbe probe,
        PostgresCluster cluster,
        SecretProjectionReference projection,
        string secretResourceVersion) => probe.VerifyAsync(
        _client,
        _claim,
        cluster,
        Placement(_claim),
        ClusterUid,
        1,
        "epoch",
        secretResourceVersion,
        projection,
        Current,
        default);

    private JsonObject? Database() => _api.Get(Cnpg, "databases", Namespace, Name(_claim));

    private void SeedDatabase(PostgresManagedDatabase claim, Action<JsonObject> change)
    {
        var item = JsonSerializer.SerializeToNode(PostgresManagedDatabaseManifests.database(claim, ClusterUid))!
            .AsObject();
        change(item);
        _api.Seed(item);
    }

    private void SeedReadyCluster(PostgresManagedDatabase claim)
    {
        var name = ClusterName(claim);
        _api.Seed(
            new JsonObject
            {
                ["apiVersion"] = Cnpg,
                ["kind"] = "Cluster",
                ["metadata"] = new JsonObject
                {
                    ["name"] = name,
                    ["namespace"] = Namespace,
                    ["uid"] = ClusterUid,
                    ["labels"] = new JsonObject
                    {
                        ["vpole.cloud/tenant-id"] = claim.TenantId,
                        ["vpole.cloud/runtime-cell-id"] = claim.Target.RuntimeCellId,
                        ["vpole.cloud/resource-deployment-id"] = claim.Target.DeploymentId,
                        ["vpole.cloud/resource-id"] = claim.ClusterId,
                    },
                },
                ["spec"] = new JsonObject
                {
                    ["instances"] = 3,
                    ["postgresql"] = new JsonObject
                    {
                        ["synchronous"] = new JsonObject
                        {
                            ["method"] = "any", ["number"] = 1, ["dataDurability"] = "required",
                            ["failoverQuorum"] = true,
                        },
                    },
                    ["affinity"] = new JsonObject
                    {
                        ["enablePodAntiAffinity"] = true,
                        ["podAntiAffinityType"] = "required",
                        ["topologyKey"] = "kubernetes.io/hostname",
                    },
                },
                ["status"] = new JsonObject { ["readyInstances"] = 3, ["currentPrimary"] = $"{name}-1" },
            });
        foreach (var instance in new[] { 1, 2, 3 })
            _api.Seed(
                new V1Pod
                {
                    Metadata = new V1ObjectMeta
                    {
                        Name = $"{name}-{instance}",
                        NamespaceProperty = Namespace,
                        Labels = PostgresManagedDatabaseManifests.podLabels(claim).ToDictionary(),
                        OwnerReferences =
                        [
                            new V1OwnerReference
                            {
                                ApiVersion = Cnpg, Kind = "Cluster", Name = name, Uid = ClusterUid, Controller = true
                            },
                        ],
                    },
                    Spec = new V1PodSpec
                        { NodeName = $"node-{instance}", Containers = [new V1Container { Name = "postgres" }] },
                    Status = new V1PodStatus
                    {
                        Phase = "Running", Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }],
                    },
                });
        _api.Seed(
            new JsonObject
            {
                ["apiVersion"] = Cnpg,
                ["kind"] = "FailoverQuorum",
                ["metadata"] = new JsonObject { ["name"] = name, ["namespace"] = Namespace },
                ["status"] = new JsonObject
                {
                    ["method"] = "ANY",
                    ["standbyNumber"] = 1,
                    ["primary"] = $"{name}-1",
                    ["standbyNames"] = new JsonArray($"{name}-3", $"{name}-2"),
                },
            });
    }

    private static string Id() => ObjectId.GenerateNewId().ToString();

    private static string Name(PostgresManagedDatabase claim) => PostgresManagedDatabaseManifests.resourceName(claim);

    private static string ClusterName(PostgresManagedDatabase claim) =>
        PostgresManagedDatabaseManifests.clusterName(claim);

    private static PostgresManagedDatabase Claim()
    {
        var target = Id();
        return PostgresManagedDatabase.Create(
            Id(),
            Id(),
            new PostgresDatabaseOwner("pole/seaweedfs", Id()),
            new PostgresDatabaseSource(Id(), Id(), target, "filer"),
            new PostgresDatabaseTarget(Id(), target, Id(), Namespace),
            Id(),
            DateTime.UtcNow);
    }

    private static PostgresManagedDatabase WithRevision(PostgresManagedDatabase claim, long revision) => new(
        claim.Id,
        claim.TenantId,
        claim.ClusterId,
        claim.Owner,
        claim.Source,
        claim.Target,
        claim.CredentialId,
        claim.Database,
        claim.Username,
        claim.State,
        revision,
        claim.CreatedAtUtc,
        claim.UpdatedAtUtc,
        claim.LastAuditAtUtc);

    private static PostgresCluster HighlyAvailable(PostgresManagedDatabase claim)
    {
        var cluster = PostgresCluster.Create(
            claim.TenantId,
            "shared-ha",
            Id(),
            17,
            TestData.DefaultStorageProfileId,
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(Id()),
                3,
                20,
                PostgresReplicationMode.SynchronousHa));
        Assert.Equal(3, cluster.Spec.Instances);
        return cluster;
    }

    private static ResourceDeploymentRuntimePlacementDto Placement(PostgresManagedDatabase claim) => new(
        claim.Target.DeploymentId,
        claim.ClusterId,
        claim.Target.RuntimeCellId,
        claim.Target.DeploymentTargetId,
        Namespace,
        1,
        1,
        new ResourceDeploymentComputeConfiguration(
            TestData.DefaultComputeProfileId,
            claim.Target.DeploymentTargetId,
            "Default",
            new ResourceDeploymentComputeResourceValues(250, 256),
            new ResourceDeploymentComputeResourceValues(1000, 1024),
            ComputeArchitecture.Any,
            [],
            [],
            [],
            [],
            [],
            null),
        ResourceDeploymentStatus.Applied,
        ResourceDeploymentDesiredOperation.Apply,
        Id(),
        true);

    private static PostgresSettings Settings() => new()
    {
        OperatorImage = new PostgresImageSettings { Server = "ghcr.io", Name = "cloudnative-pg/postgresql" },
    };
}
