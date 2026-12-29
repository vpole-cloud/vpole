// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json.Nodes;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Workloads;

namespace Pole.Features.Core.Kubernetes;

/// <summary>Bounded reads of owned controllers/pods. Raw native messages and specifications never leave this boundary.</summary>
public static class KubernetesWorkloadObservation
{
    public const int MaximumPods = 100;
    private const string PodTemplateHashLabel = "pod-template-hash";
    private const string ControllerRevisionLabel = "controller-revision-hash";
    private const string WaitFieldPath = "spec.initContainers{" + NetworkPolicyWait.WorkloadContainer + "}";

    /// <summary>The image would run as root, which runtime cells do not allow.</summary>
    public const string ImageRunsAsRoot = "ImageRunsAsRoot";

    /// <summary>The image names its user, so Kubernetes cannot verify that it is not root.</summary>
    public const string ImageUserNotNumeric = "ImageUserNotNumeric";

    /// <summary>The pod waits for its network policy, so nothing of the tenant runs in it yet.</summary>
    public const string WaitingForNetworkPolicy = "WaitingForNetworkPolicy";

    private static readonly HashSet<string> SafeReasons = new(StringComparer.Ordinal)
    {
        "CrashLoopBackOff", "ImagePullBackOff", "ErrImagePull", "CreateContainerConfigError",
        "CreateContainerError", "RunContainerError", "OOMKilled", "Error", "Completed",
        "ContainerCreating", "PodInitializing", "FailedScheduling", "FailedMount",
        "FailedAttachVolume", "BackOff", "Unhealthy", "Failed", "FailedCreate", "FailedUpdate",
        "ProgressDeadlineExceeded", "ReplicaFailure", "Evicted", "Unschedulable", "ContainersNotReady",
        "FailedCreatePodSandBox", "FailedToRetrieveImagePullSecret", "InvalidImageName", "NodeLost", "DeadlineExceeded",
        ImageRunsAsRoot, ImageUserNotNumeric, WaitingForNetworkPolicy,
    };

    public static string SafeReason(string? reason) =>
        reason is not null && SafeReasons.Contains(reason) ? reason : "Other";

    /// <summary>
    ///     Kubelet reports a rejected image user only in the message. The message itself never leaves this boundary.
    /// </summary>
    public static string SafeReason(string? reason, string? message) => reason switch
    {
        "CreateContainerConfigError" or "Failed" when message is not null && message.Contains(
            "runAsNonRoot and image will run as root",
            StringComparison.Ordinal) => ImageRunsAsRoot,
        "CreateContainerConfigError" or "Failed" when message is not null && message.Contains(
            "runAsNonRoot and image has non-numeric user",
            StringComparison.Ordinal) => ImageUserNotNumeric,
        _ => SafeReason(reason),
    };

    /// <summary>The tenant can change nothing about the wait of vPole, so its events never look like those of the application.</summary>
    public static string EventReason(Corev1Event warning) => warning.InvolvedObject?.FieldPath == WaitFieldPath
        ? WaitingForNetworkPolicy
        : SafeReason(warning.Reason, warning.Message);

    private static string? SafeReasonOrNull(string? reason, string? message = null) =>
        string.IsNullOrWhiteSpace(reason) ? null : SafeReason(reason, message);

    public static bool Owns(V1ObjectMeta metadata, WorkloadIdentityLabels identity) =>
        !string.IsNullOrEmpty(metadata.Uid) && identity.ToDictionary()
            .All(pair => metadata.Labels?.TryGetValue(pair.Key, out var value) == true && value == pair.Value);

    public static long Generation(
        V1ObjectMeta metadata,
        string key,
        bool label = false) =>
        (label ? metadata.Labels : metadata.Annotations)?.TryGetValue(key, out var value) == true &&
        long.TryParse(value, out var generation)
            ? generation
            : 0;

    /// <summary>
    ///     The ReplicaSet that runs the Deployment's current pod template, found as the Deployment controller finds it: the
    ///     oldest one with an equal template. Annotations such as the native revision can lag behind the template.
    /// </summary>
    public static V1ReplicaSet? CurrentReplicaSet(V1Deployment deployment, IEnumerable<V1ReplicaSet> owned)
    {
        var desired = ComparableTemplate(deployment.Spec?.Template);
        return owned.OrderBy(replica => replica.Metadata.CreationTimestamp)
            .ThenBy(replica => replica.Metadata.Name, StringComparer.Ordinal)
            .FirstOrDefault(replica => JsonNode.DeepEquals(desired, ComparableTemplate(replica.Spec?.Template)));
    }

    /// <summary>
    ///     A pod is current when the Deployment carries the wanted generation and the pod belongs to its current ReplicaSet.
    ///     No pod is current while that ReplicaSet does not exist or may be missing from a list that was cut off.
    /// </summary>
    internal static Func<V1Pod, bool> CurrentPods(
        V1Deployment deployment,
        IEnumerable<V1ReplicaSet> owned,
        bool truncated,
        long generation) =>
        !truncated && Generation(deployment.Metadata, PoleMetadataKeys.DeploymentGeneration) == generation &&
        CurrentReplicaSet(deployment, owned)?.Metadata.Uid is { } current
            ? pod => ControlledBy(pod.Metadata, new HashSet<string>([current], StringComparer.Ordinal))
            : _ => false;

    /// <summary>
    ///     A pod is current when the StatefulSet carries the wanted generation and the pod has the revision that its
    ///     controller computed for the current template. No pod is current until the controller has seen that template.
    /// </summary>
    internal static Func<V1Pod, bool> CurrentPods(V1StatefulSet controller, long generation) =>
        Generation(controller.Metadata, PoleMetadataKeys.DeploymentGeneration) == generation &&
        controller.Status is { UpdateRevision: { Length: > 0 } revision } status &&
        status.ObservedGeneration >= controller.Metadata.Generation
            ? pod => pod.Metadata.Labels?.TryGetValue(ControllerRevisionLabel, out var actual) == true &&
                actual == revision
            : _ => false;

    private static JsonNode? ComparableTemplate(V1PodTemplateSpec? template)
    {
        var node = JsonNode.Parse(KubernetesJson.Serialize(template));
        (node?["metadata"]?["labels"] as JsonObject)?.Remove(PodTemplateHashLabel);
        return node;
    }

    public static async Task<WorkloadObservation> DeploymentAsync(
        IKubernetes client,
        string name,
        string namespaceName,
        WorkloadIdentityLabels identity,
        long generation,
        CancellationToken cancellationToken,
        bool withEvents = true)
    {
        var controller = await client.AppsV1.ReadNamespacedDeploymentAsync(
            name,
            namespaceName,
            cancellationToken: cancellationToken);
        if (!Owns(controller.Metadata, identity))
            return new UnavailableWorkloadObservation("OwnershipMismatch");
        var replicas = await client.AppsV1.ListNamespacedReplicaSetAsync(
            namespaceName,
            labelSelector: Selector(identity),
            limit: MaximumPods,
            cancellationToken: cancellationToken);
        var owned = replicas.Items
            .Where(replica => replica.Metadata.NamespaceProperty == namespaceName && Owns(replica.Metadata, identity) &&
                ControlledBy(replica.Metadata, new HashSet<string>([controller.Metadata.Uid], StringComparer.Ordinal)))
            .ToArray();
        var status = controller.Status;
        return await PodsAsync(
            client,
            namespaceName,
            identity,
            controller.Metadata,
            owned.Select(replica => replica.Metadata.Uid).ToHashSet(StringComparer.Ordinal),
            CurrentPods(controller, owned, !string.IsNullOrEmpty(replicas.Metadata.ContinueProperty), generation),
            Generation(controller.Metadata, PoleMetadataKeys.DeploymentGeneration) == generation &&
            status?.ObservedGeneration >= controller.Metadata.Generation &&
            string.IsNullOrEmpty(replicas.Metadata.ContinueProperty),
            controller.Spec.Replicas ?? 1,
            status?.Replicas ?? 0,
            status?.UpdatedReplicas ?? 0,
            status?.ReadyReplicas ?? 0,
            status?.AvailableReplicas ?? 0,
            cancellationToken,
            withEvents,
            ReleaseOfPods(owned));
    }

    /// <summary>
    ///     A pod runs the release that its ReplicaSet carries. The Deployment cannot say it: during a rollout it already
    ///     carries the new release while earlier pods still serve requests.
    /// </summary>
    private static Func<V1Pod, string?> ReleaseOfPods(IEnumerable<V1ReplicaSet> owned)
    {
        var releases = owned.ToDictionary(
            replica => replica.Metadata.Uid,
            replica => replica.Metadata.Annotations?.TryGetValue(PoleMetadataKeys.ReleaseId, out var release) == true &&
                IsReleaseId(release)
                    ? release
                    : null,
            StringComparer.Ordinal);
        return pod => pod.Metadata.OwnerReferences?.FirstOrDefault(owner => owner.Controller == true) is { } owner
            ? releases.GetValueOrDefault(owner.Uid)
            : null;
    }

    /// <summary>Anyone who may edit the ReplicaSet can write the annotation, so any other text is not passed on.</summary>
    private static bool IsReleaseId(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    /// <summary>Checks the source binding before reads; callers must revalidate again after diagnostics.</summary>
    public static async Task<bool> MatchesDeploymentBindingAsync(
        IKubernetes client,
        string name,
        string namespaceName,
        WorkloadIdentityLabels identity,
        string expectedUid,
        CancellationToken cancellationToken)
    {
        var controller = await client.AppsV1.ReadNamespacedDeploymentAsync(
            name,
            namespaceName,
            cancellationToken: cancellationToken);
        return controller.Metadata is { } metadata && metadata.Name == name &&
            metadata.NamespaceProperty == namespaceName && metadata.Uid == expectedUid && Owns(metadata, identity);
    }

    public static async Task<bool> MatchesStatefulSetBindingAsync(
        IKubernetes client,
        string name,
        string namespaceName,
        WorkloadIdentityLabels identity,
        string expectedUid,
        CancellationToken cancellationToken)
    {
        var controller = await client.AppsV1.ReadNamespacedStatefulSetAsync(
            name,
            namespaceName,
            cancellationToken: cancellationToken);
        return controller.Metadata is { } metadata && metadata.Name == name &&
            metadata.NamespaceProperty == namespaceName && metadata.Uid == expectedUid && Owns(metadata, identity);
    }

    public static async Task<WorkloadObservation> StatefulSetAsync(
        IKubernetes client,
        string name,
        string namespaceName,
        WorkloadIdentityLabels identity,
        long generation,
        CancellationToken cancellationToken,
        bool withEvents = true)
    {
        var controller = await client.AppsV1.ReadNamespacedStatefulSetAsync(
            name,
            namespaceName,
            cancellationToken: cancellationToken);
        if (!Owns(controller.Metadata, identity))
            return new UnavailableWorkloadObservation("OwnershipMismatch");
        var status = controller.Status;
        return await PodsAsync(
            client,
            namespaceName,
            identity,
            controller.Metadata,
            new HashSet<string>([controller.Metadata.Uid], StringComparer.Ordinal),
            CurrentPods(controller, generation),
            Generation(controller.Metadata, PoleMetadataKeys.DeploymentGeneration) == generation &&
            status?.ObservedGeneration >= controller.Metadata.Generation &&
            !string.IsNullOrEmpty(status.UpdateRevision) && status.CurrentRevision == status.UpdateRevision,
            controller.Spec.Replicas ?? 1,
            status?.Replicas ?? 0,
            status?.UpdatedReplicas ?? 0,
            status?.ReadyReplicas ?? 0,
            status?.AvailableReplicas ?? 0,
            cancellationToken,
            withEvents);
    }

    public static async Task<WorkloadObservation> PodsAsync(
        IKubernetes client,
        string namespaceName,
        WorkloadIdentityLabels identity,
        V1ObjectMeta controller,
        IReadOnlySet<string> controllerUids,
        Func<V1Pod, bool> isCurrent,
        bool controllerCurrent,
        int desired,
        int current,
        int updated,
        int ready,
        int available,
        CancellationToken cancellationToken,
        bool withEvents = true,
        Func<V1Pod, string?>? releaseOf = null)
    {
        if (!Owns(controller, identity))
            return new UnavailableWorkloadObservation("OwnershipMismatch");
        var listed = await client.CoreV1.ListNamespacedPodAsync(
            namespaceName,
            labelSelector: Selector(identity),
            limit: MaximumPods,
            cancellationToken: cancellationToken);
        var pods = listed.Items
            .Where(pod => pod.Metadata.NamespaceProperty == namespaceName && Owns(pod.Metadata, identity) &&
                ControlledBy(pod.Metadata, controllerUids))
            .OrderBy(pod => pod.Metadata.Name, StringComparer.Ordinal)
            .ToArray();
        var summary = pods.Select(pod => SummarizePod(pod, isCurrent(pod)) with { ReleaseId = releaseOf?.Invoke(pod) })
            .ToArray();
        var truncated = !string.IsNullOrEmpty(listed.Metadata.ContinueProperty);
        var currentPods = pods.Where(pod => pod.Metadata.DeletionTimestamp is null).ToArray();
        var rolloutCurrent = controllerCurrent && !truncated && current == desired && updated == desired &&
            currentPods.Length == desired && currentPods.All(isCurrent);
        var isReady = desired > 0 && rolloutCurrent && ready >= desired && available >= desired &&
            currentPods.All(pod => SummarizePod(pod, isCurrent(pod)).Ready);
        var events = new List<ObservedWorkloadEvent>();
        string? eventsUnavailable = withEvents ? null : ObservedWorkload.EventsNotRequested;
        try
        {
            // Eight verified UIDs, four events each: never scan or return another resource's namespace events.
            foreach (var uid in new[] { controller.Uid }.Concat(controllerUids.Order(StringComparer.Ordinal))
                         .Concat(pods.Select(pod => pod.Metadata.Uid).Order(StringComparer.Ordinal))
                         .Distinct(StringComparer.Ordinal)
                         .Take(withEvents ? 8 : 0))
            {
                var recent = await client.CoreV1.ListNamespacedEventAsync(
                    namespaceName,
                    fieldSelector: $"involvedObject.uid={uid},type=Warning",
                    limit: 4,
                    cancellationToken: cancellationToken);
                events.AddRange(
                    recent.Items
                        .Where(item => item.InvolvedObject.Uid == uid && item.Type == "Warning")
                        .Select(item => new ObservedWorkloadEvent(
                            EventReason(item),
                            item.Count ?? 1,
                            item.LastTimestamp ?? item.EventTime)));
            }
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.Forbidden
                                                           or HttpStatusCode.Unauthorized)
        {
            eventsUnavailable = "Forbidden";
        }
        catch (HttpRequestException)
        {
            eventsUnavailable = "Unavailable";
        }
        catch (HttpOperationException)
        {
            eventsUnavailable = "Unavailable";
        }

        return new ObservedWorkload(
            isReady,
            rolloutCurrent,
            desired,
            current,
            updated,
            ready,
            available,
            truncated,
            summary,
            events.OrderByDescending(item => item.LastSeenAtUtc).Take(32).ToArray(),
            eventsUnavailable);
    }

    public static ObservedWorkloadPod SummarizePod(V1Pod pod, bool currentGeneration)
    {
        // The tenant can change nothing about the wait of vPole, so its own states and restarts would only mislead.
        var containers = (pod.Status?.ContainerStatuses ?? []).Concat(pod.Status?.InitContainerStatuses ?? [])
            .Where(container => container.Name != NetworkPolicyWait.WorkloadContainer)
            .ToArray();
        var ready = pod.Metadata.DeletionTimestamp is null && pod.Status?.Phase == "Running" &&
            pod.Status.Conditions?.Any(condition => condition.Type == "Ready" && condition.Status == "True") == true &&
            pod.Status.ContainerStatuses?.Count > 0 && pod.Status.ContainerStatuses.All(container => container.Ready);
        var reasons = new[] { NetworkPolicyWait.Holds(pod) ? WaitingForNetworkPolicy : null }.Concat(
                containers.Select(container => container.State?.Waiting is { Reason: not null } waiting
                    ? SafeReasonOrNull(waiting.Reason, waiting.Message)
                    : SafeReasonOrNull(container.State?.Terminated?.Reason ?? container.LastState?.Terminated?.Reason)))
            .Concat(
                pod.Status
                    ?.Conditions
                    ?.Where(condition => condition.Status == "False")
                    .Select(condition => SafeReasonOrNull(condition.Reason)) ?? [])
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        var phase = pod.Metadata.DeletionTimestamp is not null
            ? "Terminating"
            : pod.Status?.Phase switch
            {
                "Pending" => "Pending",
                "Running" => "Running",
                "Succeeded" => "Succeeded",
                "Failed" => "Failed",
                _ => "Unknown",
            };
        return new ObservedWorkloadPod(
            pod.Metadata.Name,
            phase,
            ready,
            currentGeneration,
            containers.Sum(container => container.RestartCount),
            reasons);
    }

    private static string Selector(WorkloadIdentityLabels identity) => string.Join(
        ',',
        identity.ToDictionary().Select(pair => $"{pair.Key}={pair.Value}"));

    private static bool ControlledBy(V1ObjectMeta metadata, IReadOnlySet<string> uids) =>
        metadata.OwnerReferences?.Any(owner => owner.Controller == true && uids.Contains(owner.Uid)) == true;
}
