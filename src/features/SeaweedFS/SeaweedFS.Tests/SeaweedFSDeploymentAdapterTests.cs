// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using k8s.Models;
using Pole.Features.Postgres.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Infrastructure;
using Pole.Features.Secrets.Contracts;
using Pole.Workloads;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Infrastructure.SeaweedFSKubernetesScenario;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSDeploymentAdapterTests
{
    private static readonly string[] BucketKinds =
        ["buckets", "s3identities", "s3credentials", "s3policies", "s3policybindings"];

    private static readonly string[] OwnedKinds =
        [.. SeaweedKinds.Keys, "clusters", "secrets", "persistentvolumeclaims"];

    // Apply: admission

    [Fact]
    public async Task Apply_rejects_an_unusable_placement_without_calling_Kubernetes()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var deployment = scenario.Deployment;
        foreach (var invalid in new[]
                 {
                     deployment with { ResourceId = Id() },
                     deployment with { ResourceType = ResourceTypeId.Create("pole/redis") },
                     deployment with { Placement = deployment.Placement with { Storage = null } }
                 })
        {
            scenario.Deployment = invalid;
            AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSPlacementMissing", false);
        }

        scenario.Deployment = deployment with
        {
            Placement = deployment.Placement with
            {
                Compute = deployment.Placement.Compute with { RuntimeClassName = "kata" }
            }
        };
        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "RuntimeClassUnsupported", false);
        Assert.Empty(scenario.Api.Requests);
    }

    [Fact]
    public async Task Apply_requires_a_reclaimable_storage_class_before_any_write()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.SetReclaimPolicy("Retain");
        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSStorageReclaimUnsupported");
        Assert.Empty(scenario.Writes);
        Assert.Empty(scenario.IngressRequests);
    }

    [Fact]
    public async Task Apply_waits_for_network_policy_and_the_administrator_credential_before_any_write()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Ingress = _ => new ResourceIngressPolicyUnavailable();
        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSNetworkPolicyUnavailable");

        scenario.Ingress = _ => new ResourceIngressPolicyApplied();
        scenario.AdminSecret = new ManagedSecretUnavailable();
        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSCredentialsUnavailable");
        Assert.Empty(scenario.Writes);
    }

    // Apply: topology

    [Fact]
    public async Task Single_node_waits_for_the_operator_and_then_publishes_the_private_endpoint()
    {
        using var scenario = new SeaweedFSKubernetesScenario();

        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSNotReady");
        scenario.Reconcile();
        var result = await scenario.Adapter.ApplyAsync(scenario.Context);

        var endpoint = Assert.Single(Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(result).Endpoints);
        Assert.Equal(
            ("s3", $"{scenario.Name}-s3.{Namespace}.svc.cluster.local", 8333, "http"),
            (endpoint.Kind, endpoint.Host, endpoint.Port, endpoint.Scheme));
        Assert.Equal([scenario.Name], scenario.Names("seaweeds"));
        Assert.Equal(
            [$"{scenario.Name}-admin-config", $"{scenario.Name}-filer-config"],
            scenario.Names("secrets"));
        Assert.Empty(scenario.Names("clusters"));
        Assert.Empty(scenario.Names("adminscripts"));
        Assert.Contains("admin-secret", scenario.ReadSecret($"{scenario.Name}-admin-config", "s3.json"));
        Assert.Equal(
            "3",
            (string?)scenario.Get("seaweeds", scenario.Name)!["metadata"]!["annotations"]![
                "vpole.cloud/desired-generation"]);
    }

    [Fact]
    public async Task Repeated_apply_is_idempotent_and_keeps_the_generated_metadata_password()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        Assert.Equal([$"{scenario.Name}-metadata"], scenario.Names("clusters"));
        Assert.Equal([$"{scenario.Name}-repair"], scenario.Names("adminscripts"));
        var password = scenario.ReadSecret($"{scenario.Name}-metadata-auth", "password");
        Assert.Equal(64, password.Length);
        Assert.Contains(password, scenario.ReadSecret($"{scenario.Name}-filer-config", "filer.toml"));
        var before = scenario.Writes.Count();

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await scenario.Adapter.ApplyAsync(scenario.Context));

        Assert.Equal(before, scenario.Writes.Count());
        Assert.Equal(password, scenario.ReadSecret($"{scenario.Name}-metadata-auth", "password"));
    }

    [Fact]
    public async Task A_replicated_gateway_replaces_its_pods_in_place_before_the_instance_changes()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.AddGatewayDeployment();
        var before = scenario.Writes.Count();
        scenario.Deployment = scenario.Deployment with { DesiredGeneration = 4 };

        await scenario.Adapter.ApplyAsync(scenario.Context);

        var strategy = scenario.Api.Get<V1Deployment>(Namespace, $"{scenario.Name}-s3")!.Spec.Strategy;
        Assert.Equal("RollingUpdate", strategy.Type);
        Assert.Equal(("0", "1"), (strategy.RollingUpdate.MaxSurge.Value, strategy.RollingUpdate.MaxUnavailable.Value));
        var writes = scenario.Writes.Skip(before).Select(request => request.Resource).ToArray();
        Assert.True(Array.IndexOf(writes, "deployments") < Array.IndexOf(writes, "seaweeds"));
        Assert.Single(writes, "deployments");

        scenario.Reconcile();
        await scenario.Adapter.ApplyAsync(scenario.Context);
        Assert.Single(scenario.Writes, request => request.Resource == "deployments");
    }

    [Fact]
    public async Task A_gateway_of_another_deployment_keeps_its_rollout_strategy()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        scenario.AddGatewayDeployment(foreign: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Adapter.ApplyAsync(scenario.Context));

        Assert.DoesNotContain(scenario.Writes, request => request.Resource is "deployments" or "seaweeds");
    }

    [Fact]
    public async Task Existing_metadata_uses_the_claimed_database_without_a_dedicated_cluster()
    {
        var clusterId = Id();
        using var scenario = Existing(clusterId);
        var ready = Ready(scenario, clusterId);
        scenario.Metadata = () => ready;

        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);

        var configuration = scenario.ReadSecret($"{scenario.Name}-filer-config", "filer.toml");
        Assert.All(
            new[] { "postgres.host", "claimed_database", "claimed_user", "claimed-password" },
            value => Assert.Contains(value, configuration));
        Assert.Empty(scenario.Names("clusters"));
        Assert.False(scenario.Has("secrets", $"{scenario.Name}-metadata-auth"));
    }

    [Fact]
    public async Task Existing_metadata_waits_until_the_exact_claimed_database_is_ready()
    {
        var clusterId = Id();
        using var scenario = Existing(clusterId);
        var ready = Ready(scenario, clusterId);
        foreach (var outcome in new EnsurePostgresManagedDatabaseOutcome[]
                 {
                     new PostgresManagedDatabasePending(PostgresManagedDatabasePendingReason.DatabasePending),
                     new PostgresManagedDatabaseUnavailable(),
                     new PostgresManagedDatabaseProtectionUnavailable(),
                     ready with { Reference = ready.Reference with { PostgresClusterId = Id() } },
                     ready with { Reference = ready.Reference with { Username = "another" } },
                     ready with { Runtime = ready.Runtime with { DeploymentTargetId = Id() } },
                     ready with { Runtime = ready.Runtime with { Port = 5433 } }
                 })
        {
            scenario.Metadata = () => outcome;
            AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSMetadataPending");
        }

        Assert.Empty(scenario.Writes);
    }

    // Apply: buckets

    [Fact]
    public async Task Buckets_wait_for_the_cluster_and_then_for_their_current_credential()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var bucket = scenario.AddBucket();
        scenario.NotReady.Add("seaweeds");
        scenario.ReportedAccessKey = "previous-access";
        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSNotReady");
        scenario.Reconcile();
        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSNotReady");
        Assert.Empty(scenario.Names("buckets"));

        scenario.NotReady.Clear();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            scenario.Reconcile();
            AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSBucketsPending");
        }

        Assert.Equal(bucket.Name, (string?)scenario.Get("buckets", "b-" + bucket.Id)!["spec"]!["name"]);
        Assert.Equal(
            "previous-access",
            (string?)scenario.Get("s3credentials", "b-" + bucket.Id)!["status"]!["accessKey"]);

        scenario.ReportedAccessKey = "bucket-access";
        scenario.Reconcile();
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await scenario.Adapter.ApplyAsync(scenario.Context));
        Assert.Equal(
            "projected-secret",
            (string?)scenario.Get("s3credentials", "b-" + bucket.Id)!["spec"]!["secretRef"]!["name"]);
    }

    [Fact]
    public async Task A_retained_bucket_is_denied_and_a_restored_bucket_loses_the_denial()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var bucket = scenario.AddBucket(new DeletingSeaweedFSLifecycle(Now, Now.AddDays(7)));

        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);

        Assert.True((bool)scenario.Get("s3identities", "b-" + bucket.Id)!["spec"]!["disabled"]!);
        var policy = JsonNode.Parse(
            (string)scenario.Get("s3policies", "p-" + bucket.Id)!["spec"]!["policyDocument"]!)!["Statement"]![0]!;
        Assert.Equal(
            ("Deny", "*", "s3:*"),
            ((string?)policy["Effect"], (string?)policy["Principal"], (string?)policy["Action"]));
        Assert.Equal(
            [$"arn:aws:s3:::{bucket.Name}", $"arn:aws:s3:::{bucket.Name}/*"],
            policy["Resource"]!.AsArray().Select(value => (string)value!));
        Assert.True(scenario.Has("s3policybindings", "p-" + bucket.Id));
        Assert.Empty(scenario.Names("s3credentials"));

        scenario.Buckets[0] = bucket with { Lifecycle = new ActiveSeaweedFSLifecycle() };
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        Assert.Empty(scenario.Names("s3policies"));
        Assert.Empty(scenario.Names("s3policybindings"));
        Assert.False((bool)scenario.Get("s3identities", "b-" + bucket.Id)!["spec"]!["disabled"]!);
    }

    [Fact]
    public async Task Purging_and_deleted_buckets_are_never_applied()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.AddBucket(new PurgingSeaweedFSLifecycle(Now, Now));
        scenario.AddBucket(new DeletedSeaweedFSLifecycle(Now));
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        Assert.Empty(scenario.Names("buckets"));
    }

    // Closing access

    [Fact]
    public async Task Deletion_closes_the_gateway_without_metadata_or_credentials_and_waits_for_its_pods()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.Instance = scenario.Instance.BeginDeletion(Now, TimeSpan.FromDays(7));
        scenario.Deployment = scenario.Deployment with { DesiredGeneration = 4 };
        scenario.AdminSecret = new ManagedSecretUnavailable();
        AddPod(scenario, "gateway", "s3");
        AddPod(scenario, "filer", "filer");

        AssertFailed(await scenario.Adapter.ApplyAsync(scenario.Context), "SeaweedFSAccessClosing");
        var spec = scenario.Get("seaweeds", scenario.Name)!["spec"]!;
        Assert.Null(spec["s3"]);
        Assert.NotNull(spec["filer"]);

        scenario.Api.Delete<k8s.Models.V1Pod>(Namespace, "gateway");
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await scenario.Adapter.ApplyAsync(scenario.Context));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_inactive_instance_without_a_cluster_writes_nothing(bool prepared)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Instance = scenario.Instance with
        {
            Lifecycle = prepared ? new PreparedSeaweedFSLifecycle() : new DeletingSeaweedFSLifecycle(Now, Now)
        };
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await scenario.Adapter.ApplyAsync(scenario.Context));
        Assert.Empty(scenario.Writes);
    }

    // Delete

    [Fact]
    public async Task Delete_requires_a_purging_instance()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        AssertFailed(await scenario.Adapter.DeleteAsync(scenario.Context), "SeaweedFSPurgeNotAuthorized");
        scenario.Instance = scenario.Instance.BeginDeletion(Now, TimeSpan.FromDays(7));
        AssertFailed(await scenario.Adapter.DeleteAsync(scenario.Context), "SeaweedFSPurgeNotAuthorized");
        Assert.Empty(scenario.Api.Requests);
    }

    [Fact]
    public async Task Delete_removes_buckets_then_workloads_metadata_storage_and_network_policy_in_order()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        scenario.Finalized.UnionWith(["buckets", "adminscripts", "seaweeds", "clusters"]);
        scenario.AddBucket();
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.Reconcile();
        scenario.StartPurge(Now);

        foreach (var (code, plural) in new[]
                 {
                     ("SeaweedFSBucketCleanup", "buckets"), ("SeaweedFSRepairCleanup", "adminscripts"),
                     ("SeaweedFSCleanup", "seaweeds"), ("SeaweedFSMetadataCleanup", "clusters")
                 })
        {
            var failure = await UntilAsync(scenario, code);
            if (code == "SeaweedFSBucketCleanup")
            {
                Assert.Contains("2026-11-29 13:00:00Z", failure.FailureMessage);
                // The identity, credential and any denial stay until the operator confirms data deletion.
                Assert.NotEmpty(scenario.Names("s3identities"));
            }

            // Nothing later in the order starts while the operator still owns this stage.
            Assert.NotEmpty(scenario.Names(plural));
            AssertFailed(await scenario.Adapter.DeleteAsync(scenario.Context), code);
            scenario.CompleteFinalizers(plural);
        }

        scenario.IngressRequests.Clear();
        scenario.Ingress = _ => new ResourceIngressPolicyUnavailable();
        await UntilAsync(scenario, "SeaweedFSNetworkCleanup");
        Assert.All(OwnedKinds, plural => Assert.Empty(scenario.Names(plural)));
        Assert.DoesNotContain(scenario.Api.Requests, request => request.Verb == "patch");

        scenario.Ingress = _ => new ResourceIngressPolicyApplied();
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await scenario.Adapter.DeleteAsync(scenario.Context));
        Assert.All(scenario.IngressRequests, request => Assert.Empty(request.AllowedTcpPorts));
    }

    [Fact]
    public async Task Delete_of_an_instance_that_was_never_applied_succeeds_without_removing_anything()
    {
        using var scenario = new SeaweedFSKubernetesScenario(SeaweedFSMode.Replicated);
        scenario.StartPurge(Now);
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await scenario.Adapter.DeleteAsync(scenario.Context));
        Assert.Empty(scenario.Writes);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public async Task Delete_forces_bucket_objects_only_from_the_native_cleanup_deadline(int seconds, bool forced)
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Finalized.UnionWith(BucketKinds);
        scenario.AddBucket();
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.Reconcile();
        scenario.StartPurge(Now);
        scenario.Clock.Now = new DateTimeOffset(Now.AddHours(1).AddSeconds(seconds));

        if (!forced)
        {
            for (var attempt = 0; attempt < 5; attempt++)
                AssertFailed(await scenario.Adapter.DeleteAsync(scenario.Context), "SeaweedFSBucketCleanup");
            Assert.NotEmpty(scenario.Names("buckets"));
            Assert.DoesNotContain(scenario.Api.Requests, request => request.Verb == "patch");
            return;
        }

        AssertFailed(await scenario.Adapter.DeleteAsync(scenario.Context), "SeaweedFSBucketForcedCleanup");
        await scenario.ConvergeAsync(scenario.Adapter.DeleteAsync, reconcile: false);
        Assert.All(BucketKinds, plural => Assert.Empty(scenario.Names(plural)));
        Assert.All(
            scenario.Api.Requests.Where(request => request.Verb == "patch"),
            request => Assert.Equal("application/merge-patch+json", request.ContentType));
    }

    [Fact]
    public async Task Forced_cleanup_includes_a_bucket_whose_own_retention_is_still_running()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.Finalized.Add("buckets");
        scenario.AddBucket();
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.Reconcile();
        scenario.StartPurge(Now);
        scenario.Buckets[0] = scenario.Buckets[0] with
        {
            Lifecycle = new DeletingSeaweedFSLifecycle(Now, Now.AddDays(7))
        };
        AssertFailed(await scenario.Adapter.DeleteAsync(scenario.Context), "SeaweedFSBucketCleanup");
        Assert.True(scenario.Has("buckets", "b-" + scenario.Buckets[0].Id));

        scenario.Clock.Now = new DateTimeOffset(Now.AddHours(1));
        await scenario.ConvergeAsync(scenario.Adapter.DeleteAsync, reconcile: false);
        Assert.Empty(scenario.Names("buckets"));
    }

    [Fact]
    public async Task Apply_and_delete_refuse_an_object_owned_by_another_deployment()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        scenario.AddOwned("seaweeds", scenario.Name, "vpole.cloud/resource-deployment-id");
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Adapter.ApplyAsync(scenario.Context));
        scenario.StartPurge(Now);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Adapter.DeleteAsync(scenario.Context));
        Assert.True(scenario.Has("seaweeds", scenario.Name));
        Assert.DoesNotContain(scenario.Writes, request => request.Resource == "seaweeds");
    }

    [Fact]
    public async Task A_delayed_apply_cannot_overwrite_a_newer_generation()
    {
        using var scenario = new SeaweedFSKubernetesScenario();
        var delayed = scenario.Deployment;
        scenario.Deployment = delayed with { DesiredGeneration = 4 };
        await scenario.ConvergeAsync(scenario.Adapter.ApplyAsync);
        scenario.Deployment = delayed;
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Adapter.ApplyAsync(scenario.Context));
        Assert.Equal(
            "4",
            (string?)scenario.Get("seaweeds", scenario.Name)!["metadata"]!["annotations"]![
                "vpole.cloud/desired-generation"]);
    }

    private static void AddPod(
        SeaweedFSKubernetesScenario scenario,
        string name,
        string component) => scenario.AddOwned(
        "pods",
        name,
        configure: pod => pod["metadata"]!["labels"]!["app.kubernetes.io/component"] = component);

    private static SeaweedFSKubernetesScenario Existing(string clusterId) =>
        new(SeaweedFSMode.Replicated, new ExistingPostgresSeaweedFSMetadata(clusterId));

    private static PostgresManagedDatabaseReady Ready(SeaweedFSKubernetesScenario scenario, string clusterId) => new(
        new PostgresManagedDatabaseReference(Id(), clusterId, "claimed_database", "claimed_user"),
        new PostgresManagedDatabaseRuntime(
            "postgres.host",
            5432,
            "postgres",
            scenario.Deployment.Placement.DeploymentTargetId,
            Id(),
            Id(),
            ImmutableDictionary<string, string>.Empty),
        new PostgresManagedDatabaseCredential("claimed_user", "claimed-password"));

    private static async Task<ResourceDeploymentAdapterResult.Failed> UntilAsync(
        SeaweedFSKubernetesScenario scenario,
        string code)
    {
        for (var attempt = 0; attempt < 12; attempt++)
            if (await scenario.Adapter.DeleteAsync(scenario.Context) is ResourceDeploymentAdapterResult.Failed failure &&
                failure.FailureCode == code)
                return failure;
        throw new Xunit.Sdk.XunitException($"Deletion never reached {code}.");
    }

    private static void AssertFailed(
        ResourceDeploymentAdapterResult result,
        string code,
        bool retryable = true)
    {
        var failure = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result);
        Assert.Equal((code, retryable), (failure.FailureCode, failure.Retryable));
    }
}
