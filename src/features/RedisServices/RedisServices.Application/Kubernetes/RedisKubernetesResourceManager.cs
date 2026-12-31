// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.RedisServices.Application.Common;

namespace Pole.Features.RedisServices.Application.Kubernetes;

public sealed record RedisKubernetesApplyFailed(
    string Message
);

public sealed record RedisKubernetesApplied;

/// <summary>An object with one of our names belongs to something else. It was left unchanged.</summary>
public sealed record RedisKubernetesOwnershipConflict(
    string Message
);

/// <summary>The objects are applied, but the cluster does not let vPole delete the pod that an outdated wait holds.</summary>
public sealed record RedisKubernetesPodDeletionForbidden;

public union RedisKubernetesApplyOutcome(
    RedisKubernetesApplied,
    RedisKubernetesApplyFailed,
    RedisKubernetesPodDeletionForbidden,
    RedisKubernetesOwnershipConflict,
    RedisKubernetesStoppedLater);

/// <summary>A newer generation has stopped this Redis, so an older apply must not start it.</summary>
public sealed record RedisKubernetesStoppedLater;

/// <summary>No pod is wanted any more, or there never was a StatefulSet.</summary>
public sealed record RedisKubernetesStopped;

/// <summary>A newer generation has started this Redis, so an older stop must not end it.</summary>
public sealed record RedisKubernetesStartedLater;

public union RedisKubernetesStopOutcome(
    RedisKubernetesStopped,
    RedisKubernetesStartedLater,
    RedisKubernetesApplyFailed,
    RedisKubernetesOwnershipConflict);

public sealed record RedisKubernetesDeleted;

public union RedisKubernetesDeleteOutcome(RedisKubernetesDeleted, RedisKubernetesOwnershipConflict);

public sealed record RedisKubernetesCleanup(
    string Name,
    string Namespace,
    WorkloadIdentityLabels Identity
);

public static class RedisKubernetesResourceManager
{
    private const int MaximumDeleteAttempts = 3;

    public static async Task CreateAsync(
        IKubernetes kubernetes,
        RedisInKubernetes redis,
        CancellationToken cancellationToken = default)
    {
        redis.EnsureRuntimeActive();
        var statefulSet = redis.ToStatefulSet();
        var service = redis.ToService();

        await KubernetesExtensions.CreateIfNotExistAsync(() =>
            kubernetes.AppsV1.CreateNamespacedStatefulSetAsync(
                statefulSet,
                redis.Namespace,
                cancellationToken: cancellationToken));

        await KubernetesExtensions.CreateIfNotExistAsync(() =>
            kubernetes.CoreV1.CreateNamespacedServiceAsync(
                service,
                redis.Namespace,
                cancellationToken: cancellationToken));
    }

    public static async Task ReplaceAsync(
        IKubernetes kubernetes,
        RedisInKubernetes redis,
        CancellationToken cancellationToken = default)
    {
        redis.EnsureRuntimeActive();
        var statefulSet = redis.ToStatefulSet();
        var service = redis.ToService();

        await kubernetes.AppsV1.ReplaceNamespacedStatefulSetAsync(
            statefulSet,
            statefulSet.Metadata.Name,
            redis.Namespace,
            cancellationToken: cancellationToken);

        await kubernetes.CoreV1.ReplaceNamespacedServiceAsync(
            service,
            service.Metadata.Name,
            redis.Namespace,
            cancellationToken: cancellationToken);
    }

    public static async Task<RedisKubernetesApplyOutcome> ApplyAsync(
        IKubernetes kubernetes,
        RedisInKubernetes redis,
        RedisResourceDeploymentMetadata deploymentMetadata,
        CancellationToken cancellationToken = default)
    {
        redis.EnsureRuntimeActive();
        var stage = "preparing the Redis manifests";
        try
        {
            stage = "preparing the StatefulSet manifest";
            var statefulSet = redis.ToStatefulSet(deploymentMetadata);

            stage = "preparing the Service manifest";
            var service = redis.ToService();

            stage = "checking the volume claim";
            if (await ReadIfExistsAsync(() => kubernetes.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(
                    redis.VolumeClaimName,
                    redis.Namespace,
                    cancellationToken: cancellationToken)) is { } claim &&
                !KubernetesWorkloadObservation.Owns(claim.Metadata, redis.PlacementIdentity))
                return Conflict("PersistentVolumeClaim");

            stage = "applying the StatefulSet";
            V1StatefulSet? applied = null;
            var stoppedLater = false;
            var statefulSetApplied = await CreateOrReplaceAsync(
                async () => applied = await kubernetes.AppsV1.CreateNamespacedStatefulSetAsync(
                    statefulSet,
                    redis.Namespace,
                    cancellationToken: cancellationToken),
                async () =>
                {
                    var existing = await kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
                        statefulSet.Metadata.Name,
                        redis.Namespace,
                        cancellationToken: cancellationToken);
                    if (!KubernetesWorkloadObservation.Owns(existing.Metadata, redis.PlacementIdentity))
                        return false;
                    // The replacement below fails when the StatefulSet changes after this check.
                    if (existing.Spec.Replicas == 0 && Generation(existing) > deploymentMetadata.DesiredGeneration)
                    {
                        stoppedLater = true;
                        return true;
                    }

                    statefulSet.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
                    applied = await kubernetes.AppsV1.ReplaceNamespacedStatefulSetAsync(
                        statefulSet,
                        statefulSet.Metadata.Name,
                        redis.Namespace,
                        cancellationToken: cancellationToken);
                    return true;
                });
            if (!statefulSetApplied)
                return Conflict("StatefulSet");
            if (stoppedLater)
                return new RedisKubernetesStoppedLater();

            stage = "applying the Service";
            var serviceApplied = await CreateOrReplaceAsync(
                () => kubernetes.CoreV1.CreateNamespacedServiceAsync(
                    service,
                    redis.Namespace,
                    cancellationToken: cancellationToken),
                async () =>
                {
                    var existing = await kubernetes.CoreV1.ReadNamespacedServiceAsync(
                        service.Metadata.Name,
                        redis.Namespace,
                        cancellationToken: cancellationToken);
                    if (!KubernetesWorkloadObservation.Owns(existing.Metadata, redis.PlacementIdentity))
                        return false;

                    PreserveServiceOwnedFields(service, existing);
                    await kubernetes.CoreV1.ReplaceNamespacedServiceAsync(
                        service,
                        service.Metadata.Name,
                        redis.Namespace,
                        cancellationToken: cancellationToken);
                    return true;
                });

            if (!serviceApplied)
                return Conflict("Service");

            stage = "replacing a pod that waits for its network policy";
            return await TryDeletePodHeldByOutdatedWaitAsync(kubernetes, redis, applied!, cancellationToken)
                ? new RedisKubernetesApplied()
                : new RedisKubernetesPodDeletionForbidden();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new RedisKubernetesApplyFailed($"Unable to apply Redis in Kubernetes while {stage}.");
        }
    }

    /// <summary>
    ///     Ends the pod and keeps everything else, above all the volume claim. Only the replicas and the generation
    ///     change, so the stop needs no manifest and starts nothing.
    /// </summary>
    public static async Task<RedisKubernetesStopOutcome> StopAsync(
        IKubernetes kubernetes,
        RedisKubernetesCleanup request,
        RedisResourceDeploymentMetadata deploymentMetadata,
        CancellationToken cancellationToken = default)
    {
        var name = RedisInKubernetes.BuildStatefulSetName(request.Name);
        try
        {
            if (await ReadIfExistsAsync(() => kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
                    name,
                    request.Namespace,
                    cancellationToken: cancellationToken)) is not { } existing)
                return new RedisKubernetesStopped();
            if (!KubernetesWorkloadObservation.Owns(existing.Metadata, request.Identity))
                return Conflict("StatefulSet");

            var generation = Generation(existing);
            if (generation > deploymentMetadata.DesiredGeneration)
                return existing.Spec.Replicas == 0 ? new RedisKubernetesStopped() : new RedisKubernetesStartedLater();
            if (existing.Spec.Replicas == 0 && generation == deploymentMetadata.DesiredGeneration)
                return new RedisKubernetesStopped();

            // With the resource version, the cluster refuses the stop when the StatefulSet changed after the read.
            await kubernetes.AppsV1.PatchNamespacedStatefulSetAsync(
                new V1Patch(
                    new
                    {
                        metadata = new
                        {
                            resourceVersion = existing.Metadata.ResourceVersion,
                            annotations = deploymentMetadata.ToAnnotations(),
                        },
                        spec = new { replicas = 0 },
                    },
                    V1Patch.PatchType.MergePatch),
                name,
                request.Namespace,
                cancellationToken: cancellationToken);
            return new RedisKubernetesStopped();
        }
        catch (HttpOperationException)
        {
            return new RedisKubernetesApplyFailed("Unable to stop Redis in Kubernetes.");
        }
    }

    // The caller has checked that the object belongs to the same deployment, whose generations only grow.
    private static long Generation(V1StatefulSet statefulSet) => KubernetesWorkloadObservation.Generation(
        statefulSet.Metadata,
        PoleMetadataKeys.DeploymentGeneration);

    /// <summary>Deletes every object of this Redis. An object of another owner stays and is reported afterwards.</summary>
    public static async Task<RedisKubernetesDeleteOutcome> DeleteAsync(
        IKubernetes kubernetes,
        RedisKubernetesCleanup request,
        CancellationToken cancellationToken = default)
    {
        var statefulSetName = RedisInKubernetes.BuildStatefulSetName(request.Name);
        var statefulSetDeleted = await DeleteOwnedAsync(
            () => kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
                statefulSetName,
                request.Namespace,
                cancellationToken: cancellationToken),
            options => kubernetes.AppsV1.DeleteNamespacedStatefulSetAsync(
                statefulSetName,
                request.Namespace,
                body: options,
                cancellationToken: cancellationToken),
            request.Identity);

        var serviceName = RedisInKubernetes.BuildServiceName(request.Name);
        var serviceDeleted = await DeleteOwnedAsync(
            () => kubernetes.CoreV1.ReadNamespacedServiceAsync(
                serviceName,
                request.Namespace,
                cancellationToken: cancellationToken),
            options => kubernetes.CoreV1.DeleteNamespacedServiceAsync(
                serviceName,
                request.Namespace,
                body: options,
                cancellationToken: cancellationToken),
            request.Identity);

        if (!statefulSetDeleted)
            return Conflict("StatefulSet");

        return serviceDeleted ? new RedisKubernetesDeleted() : Conflict("Service");
    }

    /// <summary>
    ///     A StatefulSet does not replace a pod that never became ready, so a pod held by the wait would keep an old one
    ///     for ever, for example after an administrator has turned the wait off.
    /// </summary>
    /// <returns>False when there is such a pod and the cluster forbids its deletion.</returns>
    private static async Task<bool> TryDeletePodHeldByOutdatedWaitAsync(
        IKubernetes kubernetes,
        RedisInKubernetes redis,
        V1StatefulSet statefulSet,
        CancellationToken cancellationToken)
    {
        var name = redis.PodName;
        V1Pod? pod;
        try
        {
            pod = await ReadIfExistsAsync(() => kubernetes.CoreV1.ReadNamespacedPodAsync(
                name,
                redis.Namespace,
                cancellationToken: cancellationToken));
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Forbidden)
        {
            // Nearly every Redis has no such pod, so the missing right must not stop its deployment.
            return true;
        }

        if (pod is null || pod.Metadata.OwnerReferences?.Any(owner => owner.Uid == statefulSet.Metadata.Uid) != true ||
            !KubernetesWorkloadObservation.Owns(pod.Metadata, redis.PlacementIdentity) ||
            !NetworkPolicyWait.Holds(pod) ||
            pod.Status.ContainerStatuses?.Any(status =>
                status.Name == RedisResourceDeployment.ContainerName && status.State?.Running is not null) == true ||
            HasWait(pod, NetworkPolicyWait.ForWorkload(redis.NetworkPolicyWaitImage)?.Single()))
            return true;

        // The status can be old, and Redis may have started since. The default grace period lets it write a snapshot
        // before it ends, as at every other restart, so never delete this pod without one.
        var options = new V1DeleteOptions
        {
            Preconditions = new V1Preconditions
            {
                Uid = pod.Metadata.Uid,
                ResourceVersion = pod.Metadata.ResourceVersion,
            },
        };
        try
        {
            await KubernetesExtensions.DeleteIfExistsAsync(() => kubernetes.CoreV1.DeleteNamespacedPodAsync(
                name,
                redis.Namespace,
                body: options,
                cancellationToken: cancellationToken));
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            // The pod changed after the check. The next regular check of the deployment looks at it again.
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Forbidden)
        {
            return false;
        }
    }

    private static bool HasWait(V1Pod pod, V1Container? wanted) => wanted is not null &&
        pod.Spec.InitContainers.Any(container => container.Name == wanted.Name &&
            container.Image == wanted.Image &&
            container.Command?.SequenceEqual(wanted.Command, StringComparer.Ordinal) == true);

    private static RedisKubernetesOwnershipConflict Conflict(string kind) =>
        new($"A {kind} with the name of this Redis belongs to another resource.");

    /// <summary>Returns false when the object belongs to something else and was not deleted.</summary>
    private static async Task<bool> DeleteOwnedAsync<T>(
        Func<Task<T>> read,
        Func<V1DeleteOptions, Task> delete,
        WorkloadIdentityLabels identity)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        for (var attempt = 1;; attempt++)
        {
            if (await ReadIfExistsAsync(read) is not { } existing)
                return true;
            if (!KubernetesWorkloadObservation.Owns(existing.Metadata, identity))
                return false;

            var checkedObject = new V1DeleteOptions
            {
                Preconditions = new V1Preconditions
                {
                    Uid = existing.Metadata.Uid,
                    ResourceVersion = existing.Metadata.ResourceVersion,
                },
            };
            try
            {
                await KubernetesExtensions.DeleteIfExistsAsync(() => delete(checkedObject));
                return true;
            }
            catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict &&
                                                    attempt < MaximumDeleteAttempts)
            {
                // The object changed after the check, for example its status, so check it again.
            }
        }
    }

    private static async Task<T?> ReadIfExistsAsync<T>(Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read();
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Returns false when the existing object belongs to something else and was not replaced.</summary>
    private static async Task<bool> CreateOrReplaceAsync(Func<Task> createCall, Func<Task<bool>> replaceOwnedCall)
    {
        try
        {
            await createCall();
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            return await replaceOwnedCall();
        }
    }

    private static void PreserveServiceOwnedFields(V1Service desired, V1Service existing)
    {
        desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
        desired.Spec.ClusterIP = existing.Spec.ClusterIP;
        desired.Spec.ClusterIPs = existing.Spec.ClusterIPs;
        desired.Spec.HealthCheckNodePort = existing.Spec.HealthCheckNodePort;
    }
}
