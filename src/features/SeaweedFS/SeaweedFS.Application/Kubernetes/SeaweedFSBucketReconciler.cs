// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using Pole.Features.Core.Kubernetes;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.SeaweedFS.Application.Kubernetes;

internal sealed class SeaweedFSBucketReconciler(
    EnsureManagedSecretProjection ensureProjection,
    ReadManagedSecretKey readKey,
    SeaweedFSBucketOperations operations
)
{
    public Task<bool> ApplyAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSClusterManifestOptions options,
        SeaweedFSBucket bucket,
        CancellationToken ct) => bucket.Lifecycle is PurgingSeaweedFSLifecycle or DeletedSeaweedFSLifecycle
        ? Task.FromResult(true)
        : operations.RunAsync(
            bucket,
            current => current is null ? Task.FromResult(true) : ApplyCurrentAsync(objects, options, current, ct),
            ct);

    private async Task<bool> ApplyCurrentAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSClusterManifestOptions options,
        SeaweedFSBucket bucket,
        CancellationToken ct)
    {
        if (bucket.Lifecycle is PurgingSeaweedFSLifecycle or DeletedSeaweedFSLifecycle)
            return true;

        var manifests = new SeaweedFSBucketManifests(options, bucket);
        var retiring = bucket.Lifecycle is DeletingSeaweedFSLifecycle;
        var identity = await objects.ApplyAsync(SeaweedFSObjectKind.Identity, manifests.Identity(retiring), ct);
        var resource = await objects.ApplyAsync(SeaweedFSObjectKind.Bucket, manifests.Bucket(), ct);

        return retiring
            ? await RetireAsync(objects, manifests, identity, ct)
            : await ActivateAsync(objects, manifests, bucket, options, identity, resource, ct);
    }

    /// <summary>A retained bucket keeps its data but its identity is disabled and an explicit deny applies.</summary>
    private static async Task<bool> RetireAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSBucketManifests manifests,
        JsonObject identity,
        CancellationToken ct)
    {
        var policy = await objects.ApplyAsync(SeaweedFSObjectKind.Policy, manifests.DenyPolicy(), ct);
        var binding = await objects.ApplyAsync(SeaweedFSObjectKind.Binding, manifests.DenyBinding(), ct);
        return SeaweedFSCustomObjects.Ready(binding) && SeaweedFSCustomObjects.Ready(policy) &&
            SeaweedFSCustomObjects.Ready(identity);
    }

    /// <summary>Removes any deny left by a restore and projects the current credential version.</summary>
    private async Task<bool> ActivateAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSBucketManifests manifests,
        SeaweedFSBucket bucket,
        SeaweedFSClusterManifestOptions options,
        JsonObject identity,
        JsonObject resource,
        CancellationToken ct)
    {
        if (!await objects.DeleteAsync(SeaweedFSObjectKind.Binding, manifests.PolicyName, ct) ||
            !await objects.DeleteAsync(SeaweedFSObjectKind.Policy, manifests.PolicyName, ct))
            return false;

        var owner = Common.SeaweedFSCredentials.BucketOwner(bucket.SeaweedFSId, bucket.Id);
        var projection = await ensureProjection(
            new EnsureManagedSecretProjectionRequest(bucket.TenantId, owner, options.Identity.ResourceDeploymentId),
            ct);
        if (projection.Value is not SecretProjectionReference secret)
            return false;
        var credentials = await objects.ApplyAsync(
            SeaweedFSObjectKind.Credentials,
            manifests.Credentials(secret.KubernetesName),
            ct);

        var expected = await readKey(new(bucket.TenantId, owner, "accessKey"), ct);
        return expected.Value is ManagedSecretKey key && (string?)credentials["status"]?["accessKey"] == key.Value &&
            SeaweedFSCustomObjects.Ready(resource) && SeaweedFSCustomObjects.Ready(identity) &&
            SeaweedFSCustomObjects.Ready(credentials);
    }

    public Task<bool> PurgeAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSBucket bucket,
        CancellationToken ct) => operations.RunAsync(
        bucket,
        current => current?.Lifecycle is PurgingSeaweedFSLifecycle or DeletedSeaweedFSLifecycle
            ? PurgeCurrentAsync(objects, current.Id, ct)
            : Task.FromResult(false),
        ct);

    /// <summary>Removes every native object of the bucket without waiting for the operator's finalizers.</summary>
    public Task<bool> ForcePurgeAsync(
        SeaweedFSCustomObjects objects,
        SeaweedFSBucket bucket,
        CancellationToken ct) => operations.RunAsync(
        bucket,
        current => current is null ? Task.FromResult(true) : ForcePurgeCurrentAsync(objects, current.Id, ct),
        ct);

    private static async Task<bool> ForcePurgeCurrentAsync(
        SeaweedFSCustomObjects objects,
        string id,
        CancellationToken ct)
    {
        var name = SeaweedFSNames.Bucket(id);
        var policy = SeaweedFSNames.BucketPolicy(id);
        var removed = true;
        foreach (var (kind, objectName) in new[]
                 {
                     (SeaweedFSObjectKind.Bucket, name), (SeaweedFSObjectKind.Binding, policy),
                     (SeaweedFSObjectKind.Policy, policy), (SeaweedFSObjectKind.Credentials, name),
                     (SeaweedFSObjectKind.Identity, name),
                 })
            removed &= await objects.ForceDeleteAsync(kind, objectName, ct);
        return removed;
    }

    private static async Task<bool> PurgeCurrentAsync(
        SeaweedFSCustomObjects objects,
        string id,
        CancellationToken ct)
    {
        var name = SeaweedFSNames.Bucket(id);
        var policy = SeaweedFSNames.BucketPolicy(id);
        // Keep the deny binding until the operator has confirmed data deletion via the Bucket finalizer.
        return await objects.DeleteAsync(SeaweedFSObjectKind.Bucket, name, ct) &&
            await objects.DeleteAsync(SeaweedFSObjectKind.Binding, policy, ct) &&
            await objects.DeleteAsync(SeaweedFSObjectKind.Policy, policy, ct) &&
            await objects.DeleteAsync(SeaweedFSObjectKind.Credentials, name, ct) &&
            await objects.DeleteAsync(SeaweedFSObjectKind.Identity, name, ct);
    }
}

/// <summary>Native objects that represent one managed bucket on its instance.</summary>
internal sealed class SeaweedFSBucketManifests(
    SeaweedFSClusterManifestOptions options,
    SeaweedFSBucket bucket
)
{
    private readonly object _cluster = new { name = options.Name };

    public string Name { get; } = SeaweedFSNames.Bucket(bucket.Id);

    public string PolicyName { get; } = SeaweedFSNames.BucketPolicy(bucket.Id);

    public object Identity(bool disabled) => Manifest(
        "S3Identity",
        Name,
        new { seaweedRef = _cluster, disabled });

    public object Bucket()
    {
        var replicated = options.Mode == SeaweedFSMode.Replicated;
        return Manifest(
            "Bucket",
            Name,
            new
            {
                seaweedRef = _cluster, name = bucket.Name, reclaimPolicy = "Delete", adoptExisting = false,
                placement = new
                {
                    replication = replicated ? "001" : "000", fsync = true, volumeGrowthCount = replicated ? 2 : 1
                },
                access = new[] { new { user = Name, actions = new[] { "Read", "Write", "List" } } },
            });
    }

    public object DenyPolicy()
    {
        var arn = $"arn:aws:s3:::{bucket.Name}";
        var deny = JsonSerializer.Serialize(
            new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new { Effect = "Deny", Principal = "*", Action = "s3:*", Resource = new[] { arn, $"{arn}/*" } }
                },
            });
        return Manifest("S3Policy", PolicyName, new { seaweedRef = _cluster, policyDocument = deny });
    }

    public object DenyBinding() => Manifest(
        "S3PolicyBinding",
        PolicyName,
        new
        {
            seaweedRef = _cluster, policyRef = new { name = PolicyName },
            subjects = new[] { new { kind = "Bucket", name = Name } }
        });

    public object Credentials(string secretName) => Manifest(
        "S3Credentials",
        Name,
        new
        {
            seaweedRef = _cluster, identityRef = new { name = Name },
            secretRef = new { name = secretName, accessKeyField = "accessKey", secretKeyField = "secretKey" }
        });

    private object Manifest(
        string kind,
        string name,
        object spec) => new
    {
        apiVersion = SeaweedFSClusterManifests.SeaweedApiVersion,
        kind,
        metadata = new { name, @namespace = options.Namespace, labels = options.Identity.ToDictionary() },
        spec,
    };
}
