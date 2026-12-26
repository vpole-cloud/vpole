// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;

namespace Pole.Features.RedisServices.Application.Kubernetes;

public sealed record RedisKubernetesApplyFailed(
    string Message
);

public sealed record RedisKubernetesApplied;

/// <summary>An object with one of our names belongs to something else. It was left unchanged.</summary>
public sealed record RedisKubernetesOwnershipConflict(
    string Message
);

public union RedisKubernetesApplyOutcome(
    RedisKubernetesApplied,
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
            var statefulSetApplied = await CreateOrReplaceAsync(
                () => kubernetes.AppsV1.CreateNamespacedStatefulSetAsync(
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

                    statefulSet.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
                    await kubernetes.AppsV1.ReplaceNamespacedStatefulSetAsync(
                        statefulSet,
                        statefulSet.Metadata.Name,
                        redis.Namespace,
                        cancellationToken: cancellationToken);
                    return true;
                });
            if (!statefulSetApplied)
                return Conflict("StatefulSet");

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

            return serviceApplied ? new RedisKubernetesApplied() : Conflict("Service");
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
