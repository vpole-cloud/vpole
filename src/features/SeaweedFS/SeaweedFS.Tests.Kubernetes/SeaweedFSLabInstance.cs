// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Testing;
using Pole.Workloads;

namespace Pole.Features.SeaweedFS.Tests.Kubernetes;

/// <summary>An instance on the three labelled nodes of the lab, with the adapter that vPole applies it with.</summary>
internal static class SeaweedFSLabInstance
{
    public const string ComputePoolLabel = "vpole.cloud/compute-pool";

    public static (SeaweedFSService Instance, ResourceDeploymentReconciliationSnapshot Deployment) Create(
        SeaweedFSMode mode,
        string namespaceName,
        KubernetesLabTarget target)
    {
        var instance = SeaweedFSFactory.Create(
            Id(),
            "media",
            Id(),
            new(
                mode,
                new(1, Id()),
                mode == SeaweedFSMode.Replicated
                    ? new DedicatedPostgresSeaweedFSMetadata()
                    : new EmbeddedSeaweedFSMetadata()),
            ImmutableHashSet<string>.Empty,
            Id(),
            new(1, 1, 1, 1));
        var deployment = new ResourceDeploymentReconciliationSnapshot(
            Id(),
            instance.TenantId,
            SeaweedFSResourceDeployment.ResourceType,
            instance.Id,
            instance.ResourceGroupId,
            Id(),
            Id(),
            1,
            1,
            1,
            DateTime.UtcNow,
            new ResourceDeploymentResolvedPlacementSnapshot(
                Id(),
                1,
                namespaceName,
                null,
                new ResourceDeploymentStorageConfiguration(
                    instance.Spec.Storage.StorageProfileId,
                    target.StorageClassName),
                new ResourceDeploymentComputeConfiguration(
                    Id(),
                    "target",
                    "Three nodes",
                    new ResourceDeploymentComputeResourceValues(50, 128),
                    new ResourceDeploymentComputeResourceValues(1000, 512),
                    ComputeArchitecture.Any,
                    [],
                    [],
                    [
                        new ResourceDeploymentNodeAffinityTerm(
                        [
                            new ResourceDeploymentNodeAffinityExpression(
                                ComputePoolLabel,
                                ComputeNodeAffinityOperator.Exists,
                                [])
                        ])
                    ],
                    [],
                    [
                        new ResourceDeploymentToleration(
                            "vpole.cloud/dedicated",
                            ComputeTolerationOperator.Equal,
                            "isolated",
                            ComputeTaintEffect.NoSchedule,
                            null)
                    ],
                    null)));
        return (instance, deployment);
    }

    public static SeaweedFSDeploymentAdapter Adapter(SeaweedFSService instance, IKubernetes client) => new(
        (
            _, _,
            _) => Task.FromResult<SeaweedFSService?>(instance),
        (
            _, _,
            _) => Task.FromResult<IReadOnlyList<SeaweedFSBucket>>([]),
        (
                _, _,
                _) =>
            Task.FromResult<ReadManagedSecretOutcome>(
                new ManagedSecretValues(
                    Id(),
                    "admin",
                    ManagedSecretKubernetesType.Opaque,
                    1,
                    ImmutableDictionary<string, string>.Empty
                        .Add("accessKey", "admin-access")
                        .Add("secretKey", Guid.NewGuid().ToString("N")))),
        (_, _) => throw new InvalidOperationException("The metadata cluster is dedicated."),
        new LabClientProvider(client),
        new SeaweedFSBucketReconciler(
            (_, _) => throw new InvalidOperationException("The instance has no buckets."),
            (_, _) => throw new InvalidOperationException("The instance has no buckets."),
            new SeaweedFSBucketOperations(
                null!,
                (
                    _, _,
                    _, _) => Task.FromResult<SeaweedFSBucket?>(null))),
        new SeaweedFSIngress((_, _) =>
            Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied())),
        Options.Create(new SeaweedFSSettings()),
        TimeProvider.System);

    private static string Id() => ObjectId.GenerateNewId().ToString();

    private sealed class LabClientProvider(
        IKubernetes client
    ) : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(client);

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(client);
    }
}
