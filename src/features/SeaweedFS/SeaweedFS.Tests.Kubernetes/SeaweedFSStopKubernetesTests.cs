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
using MongoDB.Bson;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Domain;
using Pole.Testing;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Kubernetes;

/// <summary>
///     The operator does not run an instance without masters, filers or gateways, so an instance stops only without its
///     <c>Seaweed</c> object. These tests show that its volumes and buckets outlive that object. How long a step takes is
///     recorded and not asserted.
/// </summary>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "SeaweedFS")]
public sealed class SeaweedFSStopKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    private const string Hibernation = "cnpg.io/hibernation";
    private const string BucketName = "app-objects";

    private static readonly SeaweedFSObjectKind[] BucketKinds =
        [SeaweedFSObjectKind.Identity, SeaweedFSObjectKind.Bucket, SeaweedFSObjectKind.Credentials];

    [KubernetesFact("topology", "seaweedfs")]
    public Task Single_node_returns_with_its_objects_after_its_Seaweed_object_was_removed() => StopAndStartAsync(
        nameof(Single_node_returns_with_its_objects_after_its_Seaweed_object_was_removed),
        SeaweedFSMode.SingleNode,
        claims: 3);

    [KubernetesFact("topology", "cnpg", "seaweedfs")]
    public Task Replicated_instance_returns_with_its_objects_after_its_Seaweed_object_was_removed() =>
        StopAndStartAsync(
            nameof(Replicated_instance_returns_with_its_objects_after_its_Seaweed_object_was_removed),
            SeaweedFSMode.Replicated,
            claims: 9);

    private async Task StopAndStartAsync(
        string scenario,
        SeaweedFSMode mode,
        int claims)
    {
        var journal = new TestPhaseJournal(scenario);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        var ct = timeout.Token;
        var (instance, deployment) = SeaweedFSLabInstance.Create(mode, NamespaceName, Target);
        var options = SeaweedFSDeploymentAdapter.Options(instance, deployment);
        var objects = new SeaweedFSCustomObjects(
            Kubernetes,
            NamespaceName,
            options.Identity.ToDictionary(),
            deployment.DesiredGeneration);
        await ApplyAsync(instance, deployment, ct);
        Step(journal, "created");

        var bucket = SeaweedFSBucket.Create(instance.TenantId, instance.Id, BucketName, Id());
        var credentials = new BasicAWSCredentials($"key{Guid.NewGuid():N}", Guid.NewGuid().ToString("N"));
        await CreateBucketAsync(objects, new SeaweedFSBucketManifests(options, bucket), credentials, ct);
        var before = Guid.NewGuid().ToString("N");
        await WriteAsync(instance, credentials, "before", before, ct);
        Assert.Equal(before, await ReadAsync(instance, credentials, "before", ct));
        Step(journal, "written");
        var claimsBefore = await ClaimsAsync(ct);
        Assert.Equal(claims, claimsBefore.Count);
        var inventory = await InventoryAsync(ct);
        var gateway = $"Service/{SeaweedFSNames.S3Service(instance.Id)}";
        Assert.Contains(gateway, inventory.Keys);

        await StopAsync(objects, options, ct);
        Step(journal, "stopped");
        await AssertStaysStoppedAsync(TimeSpan.FromSeconds(20), ct);
        Assert.Equal(claimsBefore, await ClaimsAsync(ct));
        var stopped = await InventoryAsync(ct);
        foreach (var item in inventory.Keys.Except(stopped.Keys))
            Step(journal, $"gone: {item.Replace(options.Name, "sw", StringComparison.Ordinal)}");
        // The credentials and the objects of the bucket stay, and so do the services of the metadata cluster.
        Assert.Equal(Kept(inventory), Kept(stopped));
        Assert.Equal(
            mode == SeaweedFSMode.Replicated ? 3 : 0,
            stopped.Keys.Count(item => item.StartsWith("Service/", StringComparison.Ordinal)));
        Assert.DoesNotContain(gateway, stopped.Keys);

        Step(journal, "start requested");
        if (mode == SeaweedFSMode.Replicated)
        {
            await HibernateMetadataAsync(options, "off", ct);
            await UntilAsync(
                async () => (await MetadataPodsAsync(options, ct)).Count(IsReady) == 3,
                "The metadata cluster did not start.",
                TimeSpan.FromMinutes(8),
                ct);
            Step(journal, "metadata started");
        }

        await ApplyAsync(instance, deployment, ct);
        Step(journal, "started");
        Assert.Equal(before, await ReadAsync(instance, credentials, "before", ct));
        Step(journal, "read");
        var after = Guid.NewGuid().ToString("N");
        await WriteAsync(instance, credentials, "after", after, ct);
        Assert.Equal(after, await ReadAsync(instance, credentials, "after", ct));
        Assert.Equal(claimsBefore, await ClaimsAsync(ct));
        await WaitForBucketAsync(objects, bucket, ct);
        var started = await InventoryAsync(ct);
        Assert.Equal(Kept(inventory), Kept(started));
        // Applications know the gateway by the name of its service. The service itself is a new one.
        Assert.Equal(inventory.Keys.Order(StringComparer.Ordinal), started.Keys.Order(StringComparer.Ordinal));
        Assert.NotEqual(inventory[gateway], started[gateway]);
        Step(journal, "checked");
    }

    /// <summary>CI publishes a step as a hash with the time since the start of the test.</summary>
    private static void Step(TestPhaseJournal journal, string name) => journal.Record(TestPhase.Action, name);

    /// <summary>The repair script comes first, because its job would go on to start pods without the instance.</summary>
    private async Task StopAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSClusterManifestOptions options,
        CancellationToken ct)
    {
        var limit = TimeSpan.FromMinutes(6);
        if (options.Mode == SeaweedFSMode.Replicated)
            await UntilAsync(
                () => DeleteAsync(objects, SeaweedFSObjectKind.Repair, $"{options.Name}-repair", ct),
                "The repair script did not go away.",
                limit,
                ct);
        await UntilAsync(
            () => DeleteAsync(objects, SeaweedFSObjectKind.Cluster, options.Name, ct),
            "The Seaweed object did not go away.",
            limit,
            ct);
        if (options.Mode == SeaweedFSMode.Replicated)
        {
            // The filers have to be gone before the database that they write to.
            await UntilAsync(
                async () => (await PodsAsync(ct)).All(IsMetadata),
                "The pods of the instance did not stop.",
                limit,
                ct);
            await HibernateMetadataAsync(options, "on", ct);
        }

        await UntilAsync(async () => (await PodsAsync(ct)).Count == 0, "A pod did not stop.", limit, ct);
    }

    /// <summary>The operator can write the status between the read and the deletion. Then the next attempt deletes.</summary>
    private static async Task<bool> DeleteAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSObjectKind kind,
        string name,
        CancellationToken ct)
    {
        try
        {
            return await objects.DeleteAsync(kind, name, ct);
        }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    private async Task AssertStaysStoppedAsync(TimeSpan period, CancellationToken ct)
    {
        for (var second = 0; second < period.TotalSeconds; second++)
        {
            Assert.Empty(await PodsAsync(ct));
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private Task HibernateMetadataAsync(
        SeaweedFSClusterManifestOptions options,
        string value,
        CancellationToken ct) => Kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
        new V1Patch(
            new JsonObject
            {
                ["metadata"] = new JsonObject { ["annotations"] = new JsonObject { [Hibernation] = value } },
            }.ToJsonString(),
            V1Patch.PatchType.MergePatch),
        SeaweedFSObjectKind.Postgres.Group,
        "v1",
        NamespaceName,
        SeaweedFSObjectKind.Postgres.Plural,
        $"{options.Name}-metadata",
        cancellationToken: ct);

    private async Task ApplyAsync(
        SeaweedFSService instance,
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken ct)
    {
        var adapter = SeaweedFSLabInstance.Adapter(instance, Kubernetes);
        await UntilAsync(
            async () =>
            {
                var result = await adapter.ApplyAsync(new ResourceDeploymentReconciliationContext(deployment), ct);
                Assert.True(
                    result is not ResourceDeploymentAdapterResult.Failed { Retryable: false },
                    result.ToString());
                return result is ResourceDeploymentAdapterResult.Succeeded;
            },
            "The instance did not become ready.",
            TimeSpan.FromMinutes(10),
            ct);
    }

    private async Task CreateBucketAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSBucketManifests manifests,
        BasicAWSCredentials credentials,
        CancellationToken ct)
    {
        var secret = $"{manifests.Name}-keys";
        var keys = credentials.GetCredentials();
        await Kubernetes.CoreV1.CreateNamespacedSecretAsync(
            new V1Secret
            {
                Metadata = new V1ObjectMeta { Name = secret },
                StringData = new Dictionary<string, string>
                {
                    ["accessKey"] = keys.AccessKey,
                    ["secretKey"] = keys.SecretKey,
                },
            },
            NamespaceName,
            cancellationToken: ct);
        await objects.ApplyAsync(SeaweedFSObjectKind.Identity, manifests.Identity(disabled: false), ct);
        await objects.ApplyAsync(SeaweedFSObjectKind.Bucket, manifests.Bucket(), ct);
        await objects.ApplyAsync(SeaweedFSObjectKind.Credentials, manifests.Credentials(secret), ct);
        await WaitForBucketAsync(objects, manifests.Name, ct);
    }

    private Task WaitForBucketAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSBucket bucket,
        CancellationToken ct) => WaitForBucketAsync(objects, SeaweedFSNames.Bucket(bucket.Id), ct);

    private async Task WaitForBucketAsync(
        SeaweedFSCustomObjects objects,
        string name,
        CancellationToken ct)
    {
        foreach (var kind in BucketKinds)
            await UntilAsync(
                async () => await objects.ReadAsync(kind, name, ct) is { } resource &&
                    SeaweedFSCustomObjects.Ready(resource),
                $"The bucket object of the kind '{kind.Plural}' did not become ready.",
                TimeSpan.FromMinutes(5),
                ct);
    }

    private Task WriteAsync(
        SeaweedFSService instance,
        AWSCredentials credentials,
        string key,
        string value,
        CancellationToken ct) => UseBucketAsync(
        instance,
        credentials,
        client => client.PutObjectAsync(
            new PutObjectRequest { BucketName = BucketName, Key = key, ContentBody = value },
            ct),
        ct);

    private Task<string> ReadAsync(
        SeaweedFSService instance,
        AWSCredentials credentials,
        string key,
        CancellationToken ct) => UseBucketAsync(
        instance,
        credentials,
        async client =>
        {
            using var response = await client.GetObjectAsync(BucketName, key, ct);
            using var reader = new StreamReader(response.ResponseStream);
            return await reader.ReadToEndAsync(ct);
        },
        ct);

    /// <summary>A gateway that just started can still load the identities, so an error is tried again for a while.</summary>
    private async Task<T> UseBucketAsync<T>(
        SeaweedFSService instance,
        AWSCredentials credentials,
        Func<IAmazonS3, Task<T>> action,
        CancellationToken ct)
    {
        for (var attempt = 1;; attempt++)
        {
            await using var forward = await KubernetesPortForwardSession.StartAsync(
                Target,
                NamespaceName,
                $"service/{SeaweedFSNames.S3Service(instance.Id)}",
                remotePort: 8333,
                ct);
            using var client = new AmazonS3Client(
                credentials,
                new AmazonS3Config
                {
                    ServiceURL = $"http://127.0.0.1:{forward.LocalPort}",
                    ForcePathStyle = true,
                    AuthenticationRegion = "us-east-1",
                });
            try
            {
                return await action(client);
            }
            catch (Exception error) when (attempt < 40 && error is AmazonClientException or AmazonServiceException
                                              or HttpRequestException)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task<IReadOnlyList<V1Pod>> PodsAsync(CancellationToken ct) =>
    [
        .. (await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName, cancellationToken: ct)).Items.Where(pod =>
            pod.Status?.Phase is not ("Succeeded" or "Failed")),
    ];

    private async Task<IReadOnlyList<V1Pod>> MetadataPodsAsync(
        SeaweedFSClusterManifestOptions options,
        CancellationToken ct) =>
    [
        .. (await PodsAsync(ct)).Where(pod => IsMetadata(pod) &&
            pod.Metadata.Labels["cnpg.io/cluster"] == $"{options.Name}-metadata"),
    ];

    private static bool IsMetadata(V1Pod pod) => pod.Metadata.Labels?.ContainsKey("cnpg.io/cluster") == true;

    private static bool IsReady(V1Pod pod) => pod.Metadata.DeletionTimestamp is null &&
        pod.Status?.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true;

    /// <summary>The UID of each claim by its name.</summary>
    private async Task<SortedDictionary<string, string>> ClaimsAsync(CancellationToken ct) => new(
        (await Kubernetes.CoreV1.ListNamespacedPersistentVolumeClaimAsync(NamespaceName, cancellationToken: ct)).Items
        .ToDictionary(claim => claim.Metadata.Name, claim => claim.Metadata.Uid),
        StringComparer.Ordinal);

    /// <summary>The UID of each object that can go away with the instance, by its kind and name.</summary>
    private async Task<Dictionary<string, string>> InventoryAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, string>();
        Add(
            "Service",
            (await Kubernetes.CoreV1.ListNamespacedServiceAsync(NamespaceName, cancellationToken: ct)).Items);
        Add("Secret", (await Kubernetes.CoreV1.ListNamespacedSecretAsync(NamespaceName, cancellationToken: ct)).Items);
        Add(
            "ConfigMap",
            (await Kubernetes.CoreV1.ListNamespacedConfigMapAsync(NamespaceName, cancellationToken: ct)).Items);
        Add(
            "StatefulSet",
            (await Kubernetes.AppsV1.ListNamespacedStatefulSetAsync(NamespaceName, cancellationToken: ct)).Items);
        Add(
            "Deployment",
            (await Kubernetes.AppsV1.ListNamespacedDeploymentAsync(NamespaceName, cancellationToken: ct)).Items);
        foreach (var kind in BucketKinds)
        {
            var list = JsonSerializer.SerializeToNode(
                await Kubernetes.CustomObjects.ListNamespacedCustomObjectAsync(
                    kind.Group,
                    "v1",
                    NamespaceName,
                    kind.Plural,
                    cancellationToken: ct))!;
            foreach (var item in list["items"]!.AsArray())
                found.Add($"{kind.Plural}/{(string)item!["metadata"]!["name"]!}", (string)item["metadata"]!["uid"]!);
        }

        return found;

        void Add<T>(string kind, IEnumerable<T> items)
            where T : IKubernetesObject<V1ObjectMeta>
        {
            foreach (var item in items)
                found.Add($"{kind}/{item.Metadata.Name}", item.Metadata.Uid);
        }
    }

    /// <summary>What must stay the same object: the secrets, and the bucket with its identity and credentials.</summary>
    private static IEnumerable<KeyValuePair<string, string>> Kept(Dictionary<string, string> inventory) => inventory
        .Where(item => item.Key.StartsWith("Secret/", StringComparison.Ordinal) ||
            BucketKinds.Any(kind => item.Key.StartsWith($"{kind.Plural}/", StringComparison.Ordinal)))
        .OrderBy(item => item.Key, StringComparer.Ordinal);

    private static Task UntilAsync(
        Func<Task<bool>> condition,
        string message,
        TimeSpan limit,
        CancellationToken ct) => TestWait.UntilAsync(_ => condition(), limit, message, ct, TimeSpan.FromSeconds(1));

    private static string Id() => ObjectId.GenerateNewId().ToString();
}
