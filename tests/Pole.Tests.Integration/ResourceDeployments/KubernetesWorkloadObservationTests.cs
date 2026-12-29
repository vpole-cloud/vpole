// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class KubernetesWorkloadObservationTests
{
    private static readonly WorkloadIdentityLabels Identity = new(
        "tenant",
        "group",
        "scope",
        "cell",
        "target",
        "Test",
        "resource",
        "deployment");

    [Theory]
    [InlineData("current", true, true)]
    [InlineData("previous-generation", false, false)]
    [InlineData("pods-truncated", false, true)]
    [InlineData("replica-sets-truncated", false, false)]
    // Replicas and template changed in one write: the spec is observed before the new ReplicaSet exists, and the
    // native revision still names the old one.
    [InlineData("only-the-old-replica-set", false, false)]
    [InlineData("old-replica-set-with-the-current-revision", false, false)]
    [InlineData("counters-behind", false, true)]
    public async Task Readiness_requires_complete_current_rollout_and_owned_pods(
        string scenario,
        bool expectedReady,
        bool expectedCurrentPod)
    {
        var truncated = scenario == "pods-truncated";
        var controller = new V1Deployment
        {
            Metadata = Metadata("application", "controller"),
            Spec = new V1DeploymentSpec
                { Replicas = 1, Template = new V1PodTemplateSpec { Metadata = Metadata("template", "template") } },
            Status = new V1DeploymentStatus
                { ObservedGeneration = 3, Replicas = 1, UpdatedReplicas = 1, ReadyReplicas = 1, AvailableReplicas = 1 },
        };
        controller.Metadata.Annotations["deployment.kubernetes.io/revision"] = "7";
        if (scenario == "previous-generation")
            controller.Metadata.Annotations[PoleMetadataKeys.DeploymentGeneration] = "1";
        if (scenario == "counters-behind")
            controller.Status.UpdatedReplicas = 0;
        var replica = ReplicaSet("replica", controller, "7");
        var replicas = new List<V1ReplicaSet> { replica };
        if (scenario is "only-the-old-replica-set" or "old-replica-set-with-the-current-revision")
            replica.Spec.Template.Metadata.Annotations["example.test/setting"] = "old";
        if (scenario == "old-replica-set-with-the-current-revision")
            replicas.Add(ReplicaSet("new-replica", controller, "6"));
        var pod = Pod("current", "pod", "replica", 2);
        var foreign = Pod("foreign-secret-canary", "foreign", "replica", 2);
        foreign.Metadata.Labels["vpole.cloud/tenant-id"] = "other-tenant";
        var unrelated = Pod("unrelated-secret-canary", "unrelated", "other-controller", 2);
        using var handler = new ReadHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/application", StringComparison.Ordinal)
                ?
                KubernetesJson.Serialize(controller)
                : request.RequestUri.AbsolutePath.EndsWith("/replicasets", StringComparison.Ordinal)
                    ? KubernetesJson.Serialize(
                        new V1ReplicaSetList
                        {
                            Metadata = new V1ListMeta
                                { ContinueProperty = scenario == "replica-sets-truncated" ? "more" : null },
                            Items = replicas,
                        })
                    : request.RequestUri.AbsolutePath.EndsWith("/pods", StringComparison.Ordinal)
                        ? KubernetesJson.Serialize(
                            new V1PodList
                            {
                                Metadata = new V1ListMeta
                                    { ContinueProperty = truncated ? "secret-canary-cursor" : null },
                                Items = [pod, foreign, unrelated],
                            })
                        : "{\"apiVersion\":\"v1\",\"kind\":\"EventList\",\"metadata\":{},\"items\":[]}");
        using var client = new Kubernetes(
            new KubernetesClientConfiguration { Host = "http://observation.test" },
            handler);
        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                client,
                "application",
                "owned",
                Identity,
                2,
                CancellationToken.None));
        Assert.Equal(expectedReady, observed.Ready);
        Assert.Equal(truncated, observed.PodsTruncated);
        Assert.Equal("current", Assert.Single(observed.Pods).Name);
        Assert.Equal(expectedCurrentPod, observed.Pods[0].CurrentGeneration);
        Assert.Equal(4, observed.Pods[0].RestartCount);
        Assert.Equal("Other", Assert.Single(observed.Pods[0].Reasons));
        Assert.DoesNotContain("secret-canary", JsonSerializer.Serialize(observed));
        var podQuery = Assert.Single(
            handler.Requests,
            uri => uri.AbsolutePath.EndsWith("/pods", StringComparison.Ordinal));
        foreach (var key in Identity.ToDictionary().Keys)
            Assert.Contains(key, Uri.UnescapeDataString(podQuery.Query));
        Assert.Contains("limit=100", podQuery.Query);
        foreach (var uri in handler.Requests.Where(uri => uri.AbsolutePath.EndsWith(
                     "/events",
                     StringComparison.Ordinal)))
        {
            Assert.Contains("involvedObject.uid=", Uri.UnescapeDataString(uri.Query));
            Assert.Contains("limit=4", uri.Query);
            Assert.DoesNotContain("foreign", uri.Query);
        }
    }

    public static TheoryData<V1ContainerState, bool> WaitStates { get; } = new()
    {
        { new V1ContainerState { Running = new V1ContainerStateRunning() }, true },
        // The image of vPole and not the one of the tenant.
        { new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = "ImagePullBackOff" } }, true },
        {
            new V1ContainerState { Terminated = new V1ContainerStateTerminated { ExitCode = 1, Reason = "Error" } },
            true
        },
        {
            new V1ContainerState { Terminated = new V1ContainerStateTerminated { ExitCode = 0, Reason = "Completed" } },
            false
        },
    };

    [Theory]
    [MemberData(nameof(WaitStates))]
    public void Wait_for_the_network_policy_is_the_reason_of_a_pod_and_never_its_own_state(
        V1ContainerState state,
        bool waits)
    {
        var pod = Pod("current", "pod", "replica", 2);
        pod.Status = new V1PodStatus
        {
            Phase = "Pending",
            InitContainerStatuses =
            [
                new V1ContainerStatus { Name = NetworkPolicyWait.WorkloadContainer, State = state, RestartCount = 3 },
            ],
            ContainerStatuses =
            [
                new V1ContainerStatus
                {
                    Name = "application",
                    State = new V1ContainerState
                        { Waiting = new V1ContainerStateWaiting { Reason = "PodInitializing" } },
                    RestartCount = 1,
                },
            ],
        };

        var summary = KubernetesWorkloadObservation.SummarizePod(pod, currentGeneration: true);

        Assert.Equal(waits ? ["WaitingForNetworkPolicy", "PodInitializing"] : ["PodInitializing"], summary.Reasons);
        Assert.Equal(1, summary.RestartCount);
    }

    [Fact]
    public async Task Each_pod_names_the_release_of_its_own_replica_set()
    {
        var controller = new V1Deployment
        {
            Metadata = Metadata("application", "controller"),
            Spec = new V1DeploymentSpec
                { Replicas = 2, Template = new V1PodTemplateSpec { Metadata = Metadata("template", "template") } },
        };
        controller.Metadata.Annotations[PoleMetadataKeys.ReleaseId] = "new";
        var replicas = new Dictionary<string, string?>
            {
                ["a-new"] = "new", ["b-old"] = "old", ["c-none"] = null, ["d-foreign"] = "secret canary: token",
            }.Select(item =>
            {
                var replica = ReplicaSet(item.Key, controller, "1");
                if (item.Value is not null)
                    replica.Metadata.Annotations[PoleMetadataKeys.ReleaseId] = item.Value;
                return replica;
            })
            .ToArray();
        using var handler = new ReadHandler(request => request.RequestUri!.AbsolutePath.Split('/')[^1] switch
        {
            "application" => KubernetesJson.Serialize(controller),
            "replicasets" => KubernetesJson.Serialize(
                new V1ReplicaSetList { Metadata = new V1ListMeta(), Items = replicas }),
            "pods" => KubernetesJson.Serialize(
                new V1PodList
                {
                    Metadata = new V1ListMeta(),
                    Items = replicas.Select(replica => Pod(
                            $"pod-{replica.Metadata.Name}",
                            $"pod-{replica.Metadata.Uid}",
                            replica.Metadata.Uid,
                            2))
                        .ToArray(),
                }),
            _ => throw new InvalidOperationException("Unexpected request."),
        });
        using var client = new Kubernetes(
            new KubernetesClientConfiguration { Host = "http://observation.test" },
            handler);

        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                client,
                "application",
                "owned",
                Identity,
                2,
                CancellationToken.None,
                withEvents: false));

        Assert.Equal(["new", "old", null, null], observed.Pods.Select(pod => pod.ReleaseId));
    }

    [Fact]
    public async Task Without_events_the_same_workload_is_read_and_no_event_is_requested()
    {
        var controller = new V1Deployment
        {
            Metadata = Metadata("application", "controller"),
            Spec = new V1DeploymentSpec
                { Replicas = 1, Template = new V1PodTemplateSpec { Metadata = Metadata("template", "template") } },
            Status = new V1DeploymentStatus
                { ObservedGeneration = 3, Replicas = 1, UpdatedReplicas = 1, ReadyReplicas = 1, AvailableReplicas = 1 },
        };
        var warning = new Corev1Event
        {
            Metadata = Metadata("warning", "warning"),
            InvolvedObject = new V1ObjectReference { Uid = "controller" },
            Type = "Warning",
            Reason = "BackOff",
        };
        var wait = new Corev1Event
        {
            Metadata = Metadata("wait", "wait"),
            InvolvedObject = new V1ObjectReference
                { Uid = "pod", FieldPath = "spec.initContainers{vpole-wait-for-the-network-policy}" },
            Type = "Warning",
            Reason = "BackOff",
        };
        using var handler = new ReadHandler(request => KubernetesJson.Serialize(
            request.RequestUri!.AbsolutePath.Split('/')[^1] switch
            {
                "application" => (object)controller,
                "replicasets" => new V1ReplicaSetList
                    { Metadata = new V1ListMeta(), Items = [ReplicaSet("replica", controller, "7")] },
                "pods" => new V1PodList { Metadata = new V1ListMeta(), Items = [Pod("current", "pod", "replica", 2)] },
                _ => new Corev1EventList { Metadata = new V1ListMeta(), Items = [warning, wait] },
            }));
        using var client = new Kubernetes(
            new KubernetesClientConfiguration { Host = "http://observation.test" },
            handler);

        var complete = await ObserveAsync(withEvents: true);
        var requests = handler.Requests.Count;
        var brief = await ObserveAsync(withEvents: false);

        Assert.Equal(["BackOff", "WaitingForNetworkPolicy"], complete.Events.Select(item => item.Reason));
        Assert.Null(complete.EventsUnavailableReason);
        Assert.Equal(3, handler.Requests.Count - requests);
        Assert.DoesNotContain(
            handler.Requests.Skip(requests),
            uri => uri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal));
        Assert.Equal(JsonSerializer.Serialize(complete.WithoutEvents()), JsonSerializer.Serialize(brief));

        async Task<ObservedWorkload> ObserveAsync(bool withEvents) => Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.DeploymentAsync(
                client,
                "application",
                "owned",
                Identity,
                2,
                CancellationToken.None,
                withEvents));
    }

    [Fact]
    public void Current_replica_set_is_the_oldest_with_the_same_template()
    {
        var controller = new V1Deployment
        {
            Metadata = Metadata("application", "controller"),
            Spec = new V1DeploymentSpec
                { Template = new V1PodTemplateSpec { Metadata = Metadata("template", "template") } },
        };
        var older = ReplicaSet("older", controller, "1");
        older.Metadata.CreationTimestamp = DateTime.UnixEpoch;
        var newer = ReplicaSet("newer", controller, "2");
        newer.Metadata.CreationTimestamp = DateTime.UnixEpoch.AddDays(1);

        Assert.Equal(
            "older",
            KubernetesWorkloadObservation.CurrentReplicaSet(controller, [newer, older])?.Metadata.Uid);
        Assert.Null(KubernetesWorkloadObservation.CurrentReplicaSet(controller, []));
    }

    [Fact]
    public async Task Ownership_mismatch_stops_before_pod_or_event_reads()
    {
        var controller = new V1StatefulSet { Metadata = Metadata("database", "controller") };
        controller.Metadata.Labels["vpole.cloud/resource-deployment-id"] = "other";
        using var handler = new ReadHandler(_ => KubernetesJson.Serialize(controller));
        using var client = new Kubernetes(
            new KubernetesClientConfiguration { Host = "http://observation.test" },
            handler);
        var result = await KubernetesWorkloadObservation.StatefulSetAsync(
            client,
            "database",
            "owned",
            Identity,
            2,
            CancellationToken.None);
        Assert.Equal("OwnershipMismatch", Assert.IsType<UnavailableWorkloadObservation>(result).Reason);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void Terminating_or_old_generation_pod_never_proves_current_readiness()
    {
        var pod = Pod("old", "pod", "controller", 1);
        pod.Metadata.DeletionTimestamp = DateTime.UtcNow;
        var result = KubernetesWorkloadObservation.SummarizePod(pod, currentGeneration: false);
        Assert.False(result.Ready);
        Assert.False(result.CurrentGeneration);
        Assert.Equal("Terminating", result.Phase);
    }

    [Theory]
    [InlineData(
        "container has runAsNonRoot and image will run as root (pod: \"secret-canary\", container: app)",
        KubernetesWorkloadObservation.ImageRunsAsRoot)]
    [InlineData(
        "container has runAsNonRoot and image has non-numeric user (secret-canary), cannot verify user is non-root",
        KubernetesWorkloadObservation.ImageUserNotNumeric)]
    [InlineData("secret \"secret-canary\" not found", "CreateContainerConfigError")]
    public void Rejected_image_user_becomes_a_fixed_reason_without_the_native_message(string message, string expected)
    {
        var pod = Pod("application", "pod", "controller", 2);
        pod.Status.ContainerStatuses[0].State = new V1ContainerState
        {
            Waiting = new V1ContainerStateWaiting { Reason = "CreateContainerConfigError", Message = message },
        };

        var result = KubernetesWorkloadObservation.SummarizePod(pod, currentGeneration: true);

        Assert.Equal([expected], result.Reasons);
        Assert.Equal(
            expected == "CreateContainerConfigError" ? "Failed" : expected,
            KubernetesWorkloadObservation.SafeReason("Failed", $"Error: {message}"));
        // Stored observations are normalized again, so the fixed codes must survive a second pass.
        Assert.Equal(expected, KubernetesWorkloadObservation.SafeReason(expected));
    }

    [Theory]
    [InlineData("ready", true)]
    [InlineData("previous-generation", false)]
    [InlineData("previous-revision", false)]
    [InlineData("unlabelled-pod", false)]
    [InlineData("template-not-seen-yet", false)]
    [InlineData("revision-unknown", false)]
    public async Task StatefulSet_is_ready_when_its_pods_have_the_current_revision_even_if_events_are_forbidden(
        string scenario,
        bool expected)
    {
        var controller = new V1StatefulSet
        {
            Metadata = Metadata("database", "controller"),
            Spec = new V1StatefulSetSpec
                { Replicas = 1, Template = new V1PodTemplateSpec { Metadata = Metadata("template", "template") } },
            Status = new V1StatefulSetStatus
            {
                ObservedGeneration = 3, Replicas = 1, UpdatedReplicas = 1, ReadyReplicas = 1, AvailableReplicas = 1,
                CurrentRevision = "current", UpdateRevision = "current",
            },
        };
        var pod = Pod("database-0", "pod", "controller", 1);
        pod.Metadata.Labels["controller-revision-hash"] = "current";
        switch (scenario)
        {
            case "previous-generation":
                controller.Metadata.Annotations[PoleMetadataKeys.DeploymentGeneration] = "1";
                break;
            case "previous-revision":
                pod.Metadata.Labels["controller-revision-hash"] = "previous";
                break;
            case "unlabelled-pod":
                pod.Metadata.Labels.Remove("controller-revision-hash");
                break;
            case "template-not-seen-yet":
                controller.Status.ObservedGeneration = 2;
                break;
            case "revision-unknown":
                controller.Status.CurrentRevision = controller.Status.UpdateRevision = "";
                pod.Metadata.Labels["controller-revision-hash"] = "";
                break;
        }

        using var handler = new ReadHandler(
            request => request.RequestUri!.AbsolutePath.EndsWith("/database", StringComparison.Ordinal)
                ?
                KubernetesJson.Serialize(controller)
                : request.RequestUri.AbsolutePath.EndsWith("/pods", StringComparison.Ordinal)
                    ? KubernetesJson.Serialize(new V1PodList { Metadata = new V1ListMeta(), Items = [pod] })
                    : "{\"apiVersion\":\"v1\",\"kind\":\"Status\",\"message\":\"secret-canary\",\"code\":403}",
            HttpStatusCode.Forbidden);
        using var client = new Kubernetes(
            new KubernetesClientConfiguration { Host = "http://observation.test" },
            handler);
        var result = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.StatefulSetAsync(
                client,
                "database",
                "owned",
                Identity,
                2,
                CancellationToken.None));
        Assert.Equal(expected, result.Ready);
        Assert.Equal(expected, Assert.Single(result.Pods).CurrentGeneration);
        Assert.Equal("Forbidden", result.EventsUnavailableReason);
        Assert.DoesNotContain("secret-canary", JsonSerializer.Serialize(result));
    }

    /// <summary>The ReplicaSet of the Deployment's template, as the Deployment controller creates it.</summary>
    private static V1ReplicaSet ReplicaSet(
        string uid,
        V1Deployment controller,
        string revision)
    {
        var template
            = KubernetesJson.Deserialize<V1PodTemplateSpec>(KubernetesJson.Serialize(controller.Spec.Template));
        template.Metadata.Labels["pod-template-hash"] = uid;
        var metadata = Metadata($"application-{uid}", uid, "controller");
        metadata.Annotations["deployment.kubernetes.io/revision"] = revision;
        return new V1ReplicaSet { Metadata = metadata, Spec = new V1ReplicaSetSpec { Template = template } };
    }

    private static V1ObjectMeta Metadata(
        string name,
        string uid,
        string? parent = null,
        int generation = 2) => new()
    {
        Name = name,
        Uid = uid,
        NamespaceProperty = "owned",
        Generation = 3,
        Labels = Identity.ToDictionary(),
        Annotations = new Dictionary<string, string>
            { [PoleMetadataKeys.DeploymentGeneration] = generation.ToString() },
        OwnerReferences = parent is null
            ? []
            :
            [
                new V1OwnerReference
                    { ApiVersion = "apps/v1", Kind = "Deployment", Name = "parent", Uid = parent, Controller = true },
            ],
    };

    private static V1Pod Pod(
        string name,
        string uid,
        string parent,
        int generation) => new()
    {
        Metadata = Metadata(name, uid, parent, generation),
        Status = new V1PodStatus
        {
            Phase = "Running",
            Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }],
            ContainerStatuses =
            [
                new V1ContainerStatus
                {
                    Name = "app", Ready = true, RestartCount = 4, Image = "secret-canary-image",
                    ImageID = "secret-canary-image-id",
                    LastState = new V1ContainerState
                    {
                        Terminated = new V1ContainerStateTerminated
                            { ExitCode = 1, Reason = "secret-canary-reason", Message = "secret-canary-message" },
                    },
                },
            ],
        },
    };

    private sealed class ReadHandler(
        Func<HttpRequestMessage, string> response,
        HttpStatusCode eventsStatus = HttpStatusCode.OK
    ) : DelegatingHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Requests.Add(request.RequestUri!);
            return Task.FromResult(
                new HttpResponseMessage(
                    request.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal)
                        ? eventsStatus
                        : HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(response(request), Encoding.UTF8, "application/json"),
                });
        }
    }
}
