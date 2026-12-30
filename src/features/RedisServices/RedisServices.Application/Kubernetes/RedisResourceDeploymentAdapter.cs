// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;

namespace Pole.Features.RedisServices.Application.Kubernetes;

public sealed class RedisResourceDeploymentAdapter(
    LoadRedisById loadRedisById,
    IKubernetesClientProvider kubernetesClientProvider,
    LookupDeploymentTarget lookupDeploymentTarget,
    IOptions<NetworkPolicyWaitOptions> networkPolicyWait
) : IResourceDeploymentAdapter
{
    public Task<ImmutableList<NetworkPort>> ResolveMetricsPortsAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default) => Task.FromResult(RedisTelemetry.Resource.Sources.MetricsPorts);

    public async Task<ResourceDeploymentAdapterResult> ApplyAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default)
    {
        var validationFailure = ValidateContext(context);
        if (validationFailure is not null)
            return validationFailure;

        var redis = await loadRedisById(context.Deployment.TenantId, context.Deployment.ResourceId, cancellationToken);
        if (redis is null)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "RedisNotFound",
                "The logical Redis resource no longer exists.",
                retryable: false);

        if (redis.Lifecycle is DeletingRedisLifecycle)
            return await StopAsync(context, redis, cancellationToken);

        if (redis.Lifecycle is not ActiveRedisLifecycle)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "RedisNotActive",
                "The Redis resource is not activated.",
                retryable: false);

        // Without an answer the pod would lose its wait and restart.
        if (await lookupDeploymentTarget(context.Deployment.Placement.DeploymentTargetId, cancellationToken) is not
            DeploymentTargetLookupDto target)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "DeploymentTargetNotFound",
                "The cluster is unavailable.",
                retryable: true);

        var kubernetes = await kubernetesClientProvider.GetAsync(
            context.Deployment.Placement.DeploymentTargetId,
            cancellationToken);

        var inKubernetes = redis.ToKubernetes(
                context.Deployment.Placement.KubernetesNamespace,
                context.Deployment.Placement.Storage!,
                context.Deployment.Placement.Compute,
                Identity(context)) with
            {
                NetworkPolicyWaitImage = target.NetworkPolicy.PodsWaitForPolicy ? networkPolicyWait.Value.Image : null,
            };
        var metadata = RedisResourceDeploymentMetadata.Create(
            context.Deployment.DesiredGeneration,
            context.Deployment.UpdatedAtUtc);
        var applyResult = await RedisKubernetesResourceManager.ApplyAsync(
            kubernetes,
            inKubernetes,
            metadata,
            cancellationToken);
        // A failed apply can have written the StatefulSet too.
        if (await UndoIfDeletedAsync(context, redis, cancellationToken) is { } undone)
            return undone;
        if (applyResult is RedisKubernetesApplyFailed)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "KubernetesApplyFailed",
                "Kubernetes could not apply the Redis deployment.",
                retryable: true);
        if (applyResult is RedisKubernetesPodDeletionForbidden)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "KubernetesPodDeletionForbidden",
                "The pod waits for its network policy with outdated settings, and the cluster does not let vPole " +
                "delete it. A platform administrator must allow vPole to delete pods.",
                retryable: true);
        if (applyResult is RedisKubernetesOwnershipConflict applyConflict)
            return OwnershipConflict(applyConflict);
        if (applyResult is RedisKubernetesStoppedLater)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "RedisStoppedLater",
                "A newer request has stopped this Redis, so this one did not start it.",
                retryable: true);

        return ResourceDeploymentAdapterResult.Succeeded.Create(
        [
            ResourceDeploymentEndpointDto.Create(
                RedisConnectionEndpoints.RuntimeEndpointKind,
                inKubernetes.ClusterLocalHost,
                port: RedisConnectionEndpoints.Redis.TcpPort,
                scheme: "redis"),
        ]);
    }

    /// <summary>
    ///     An apply can outlive its lease, and Redis can be deleted meanwhile. The stop then finds no StatefulSet, and this
    ///     apply creates one afterwards. So whoever has written looks again: a deleted Redis stops, and an erased one goes.
    /// </summary>
    private async Task<ResourceDeploymentAdapterResult?> UndoIfDeletedAsync(
        ResourceDeploymentReconciliationContext context,
        Redis applied,
        CancellationToken cancellationToken)
    {
        var current = await loadRedisById(
            context.Deployment.TenantId,
            context.Deployment.ResourceId,
            cancellationToken);
        if (current?.Lifecycle is ActiveRedisLifecycle)
            return null;
        if (current?.Lifecycle is DeletingRedisLifecycle)
            return await StopAsync(context, current, cancellationToken);

        return
            await RemoveAsync(context, applied.Name, cancellationToken) is ResourceDeploymentAdapterResult.Failed failed
                ? failed
                : ResourceDeploymentAdapterResult.Failed.Create(
                    "RedisNotActive",
                    "The Redis resource was erased during this deployment.",
                    retryable: false);
    }

    private async Task<ResourceDeploymentAdapterResult> StopAsync(
        ResourceDeploymentReconciliationContext context,
        Redis redis,
        CancellationToken cancellationToken)
    {
        var kubernetes = await kubernetesClientProvider.GetAsync(
            context.Deployment.Placement.DeploymentTargetId,
            cancellationToken);
        return await RedisKubernetesResourceManager.StopAsync(
                kubernetes,
                Cleanup(context, redis.Name),
                RedisResourceDeploymentMetadata.Create(
                    context.Deployment.DesiredGeneration,
                    context.Deployment.UpdatedAtUtc),
                cancellationToken) switch
            {
                RedisKubernetesStopped => ResourceDeploymentAdapterResult.Succeeded.Create(),
                RedisKubernetesStartedLater => ResourceDeploymentAdapterResult.Failed.Create(
                    "RedisStartedLater",
                    "A newer request has started this Redis, so this one did not stop it.",
                    retryable: true),
                RedisKubernetesApplyFailed => ResourceDeploymentAdapterResult.Failed.Create(
                    "KubernetesStopFailed",
                    "Kubernetes could not stop Redis.",
                    retryable: true),
                RedisKubernetesOwnershipConflict conflict => OwnershipConflict(conflict),
            };
    }

    public async Task<ResourceDeploymentAdapterResult> DeleteAsync(
        ResourceDeploymentReconciliationContext context,
        CancellationToken cancellationToken = default)
    {
        var validationFailure = ValidateContext(context);
        if (validationFailure is not null)
            return validationFailure;

        var redis = await loadRedisById(context.Deployment.TenantId, context.Deployment.ResourceId, cancellationToken);
        if (redis is null)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "RedisNotFound",
                "The logical Redis resource no longer exists.",
                retryable: false);

        return await RemoveAsync(context, redis.Name, cancellationToken);
    }

    private async Task<ResourceDeploymentAdapterResult> RemoveAsync(
        ResourceDeploymentReconciliationContext context,
        string redisName,
        CancellationToken cancellationToken)
    {
        var kubernetes = await kubernetesClientProvider.GetAsync(
            context.Deployment.Placement.DeploymentTargetId,
            cancellationToken);
        var deleteResult = await RedisKubernetesResourceManager.DeleteAsync(
            kubernetes,
            Cleanup(context, redisName),
            cancellationToken);

        return deleteResult is RedisKubernetesOwnershipConflict deleteConflict
            ? OwnershipConflict(deleteConflict)
            : ResourceDeploymentAdapterResult.Succeeded.Create();
    }

    private static RedisKubernetesCleanup Cleanup(ResourceDeploymentReconciliationContext context, string redisName) =>
        new(redisName, context.Deployment.Placement.KubernetesNamespace, Identity(context));

    private static WorkloadIdentityLabels Identity(ResourceDeploymentReconciliationContext context) => new(
        context.Deployment.TenantId,
        context.Deployment.ResourceGroupId,
        context.Deployment.IsolationScopeId,
        context.Deployment.RuntimeCellId,
        context.Deployment.Placement.DeploymentTargetId,
        RedisResourceDeployment.KubernetesResourceTypeLabel,
        context.Deployment.ResourceId,
        context.Deployment.Id);

    // The other object can disappear without a change of this resource, so a later attempt can succeed.
    private static ResourceDeploymentAdapterResult.Failed
        OwnershipConflict(RedisKubernetesOwnershipConflict conflict) => ResourceDeploymentAdapterResult.Failed.Create(
        "KubernetesOwnershipConflict",
        conflict.Message,
        retryable: true);

    private static ResourceDeploymentAdapterResult.Failed? ValidateContext(
        ResourceDeploymentReconciliationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(
                context.Deployment.ResourceType.Value,
                RedisResourceDeployment.ResourceType.Value,
                StringComparison.Ordinal))
            return ResourceDeploymentAdapterResult.Failed.Create(
                "ResourceTypeMismatch",
                "The resource deployment is not Redis.",
                retryable: false);

        if (context.Deployment.Placement.Storage is null)
            return ResourceDeploymentAdapterResult.Failed.Create(
                "StorageConfigurationMissing",
                "The Redis placement does not contain resolved storage configuration.",
                retryable: false);

        return null;
    }
}

public static class RedisResourceDeploymentAdapterRegistration
{
    public static ResourceDeploymentAdapterDescriptor Descriptor { get; }
        = ResourceDeploymentAdapterDescriptor.Create<RedisResourceDeploymentAdapter>(
            RedisResourceDeployment.ResourceType,
            ResourcePlacementCapability.SingleTarget);
}
