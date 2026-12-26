// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.Functions.Domain;
using Pole.Workloads;

namespace Pole.Features.Functions.Runtime.Kubernetes;

/// <summary>
///     Deletes the Kubernetes objects of retired and failed revisions. Both statuses are final, so such a revision never
///     runs again; its stored record stays. A failure here only delays the cleanup until the next apply or verification
///     of the deployment: failing the deployment instead would stop the traffic of the active revision.
/// </summary>
public sealed class FunctionFinishedRevisionCleanup(
    LoadFunctionAppRevisions loadFunctionAppRevisions,
    IKubernetesClientProvider kubernetesClientProvider,
    ILogger<FunctionFinishedRevisionCleanup> logger
)
{
    public async Task RunAsync(
        FunctionApp app,
        FunctionResourcePlacement placement,
        CancellationToken cancellationToken)
    {
        var identity = new WorkloadIdentityLabels(
            app.TenantId,
            app.ResourceGroupId,
            placement.IsolationScopeId,
            placement.RuntimeCellId,
            placement.DeploymentTargetId,
            "function-app",
            app.Id,
            placement.ResourceDeploymentId);
        var objects = await ListAsync(identity, placement, cancellationToken);
        if (objects.All(item => IsCurrent(app, item)))
            return;

        // The objects were listed first. A revision that is finished now cannot have become current since then.
        var finished = (await loadFunctionAppRevisions(app, cancellationToken))
            .Where(revision => revision.Status is RetiredFunctionRevisionStatus or FailedFunctionRevisionStatus)
            .Select(revision => revision.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in objects)
        {
            if (item.RevisionId is not null && finished.Contains(item.RevisionId))
                await DeleteAsync(app, item, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<RevisionObject>> ListAsync(
        WorkloadIdentityLabels identity,
        FunctionResourcePlacement placement,
        CancellationToken cancellationToken)
    {
        var selector = string.Join(
            ",",
            identity.ToDictionary()
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value}"));
        try
        {
            var kubernetes = await kubernetesClientProvider.GetAsync(placement.DeploymentTargetId, cancellationToken);
            var services = await kubernetes.CoreV1.ListNamespacedServiceAsync(
                placement.KubernetesNamespace,
                labelSelector: selector,
                cancellationToken: cancellationToken);
            var deployments = await kubernetes.AppsV1.ListNamespacedDeploymentAsync(
                placement.KubernetesNamespace,
                labelSelector: selector,
                cancellationToken: cancellationToken);
            return
            [
                .. services.Items
                    .Where(item => KubernetesWorkloadObservation.Owns(item.Metadata, identity))
                    .Select(item => new RevisionObject(
                        "Service",
                        item.Metadata.Name,
                        RevisionId(item.Metadata),
                        ct => kubernetes.CoreV1.DeleteNamespacedServiceAsync(
                            item.Metadata.Name,
                            placement.KubernetesNamespace,
                            OnlyThisObject(item.Metadata),
                            cancellationToken: ct))),
                .. deployments.Items
                    .Where(item => KubernetesWorkloadObservation.Owns(item.Metadata, identity))
                    .Select(item => new RevisionObject(
                        "Deployment",
                        item.Metadata.Name,
                        RevisionId(item.Metadata),
                        ct => kubernetes.AppsV1.DeleteNamespacedDeploymentAsync(
                            item.Metadata.Name,
                            placement.KubernetesNamespace,
                            OnlyThisObject(item.Metadata),
                            cancellationToken: ct))),
            ];
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "[function-revision-cleanup-unavailable] App {FunctionAppId}: could not list the objects of its revisions",
                identity.ResourceId);
            return [];
        }
    }

    private async Task DeleteAsync(
        FunctionApp app,
        RevisionObject item,
        CancellationToken cancellationToken)
    {
        try
        {
            await KubernetesExtensions.DeleteIfExistsAsync(() => item.DeleteAsync(cancellationToken));
            logger.LogInformation(
                "[function-revision-cleaned-up] App {FunctionAppId}, revision {RevisionId}: deleted {Kind} {Name}",
                app.Id,
                item.RevisionId,
                item.Kind,
                item.Name);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "[function-revision-cleanup-failed] App {FunctionAppId}, revision {RevisionId}: could not delete {Kind} {Name}",
                app.Id,
                item.RevisionId,
                item.Kind,
                item.Name);
        }
    }

    private static bool IsCurrent(FunctionApp app, RevisionObject item) =>
        string.Equals(item.RevisionId, app.ActiveRevisionId, StringComparison.Ordinal) || string.Equals(
            item.RevisionId,
            app.PendingRevisionId,
            StringComparison.Ordinal);

    private static string? RevisionId(V1ObjectMeta metadata) =>
        metadata.Labels.TryGetValue(FunctionRevisionInKubernetes.RevisionIdLabel, out var revisionId)
            ? revisionId
            : null;

    private static V1DeleteOptions OnlyThisObject(V1ObjectMeta metadata) => new()
    {
        Preconditions = new V1Preconditions { Uid = metadata.Uid },
    };

    private sealed record RevisionObject(
        string Kind,
        string Name,
        string? RevisionId,
        Func<CancellationToken, Task> DeleteAsync
    );
}
