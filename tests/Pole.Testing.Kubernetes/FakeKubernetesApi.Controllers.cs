// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;

namespace Pole.Testing.Kubernetes;

public sealed partial class FakeKubernetesApi
{
    private const string PodTemplateHashLabel = "pod-template-hash";
    private const string RevisionHashLabel = "controller-revision-hash";
    private const string PodNameLabel = "statefulset.kubernetes.io/pod-name";
    private const string NameAlphabet = "bcdfghjklmnpqrstvwxz2456789";
    private bool _controllers;
    private Func<V1Container, bool> _containerReady = _ => true;
    private Func<V1Container, string?> _containerLog = _ => null;
    private int _podAddresses;

    /// <summary>
    /// Runs simulated cluster controllers after every accepted write that reaches <see cref="HandleAsync"/>,
    /// for hosts that stand in for a whole cluster.
    /// </summary>
    /// <remarks>
    /// Deployments get a ReplicaSet per pod template, ReplicaSets and StatefulSets get running, ready pods,
    /// StatefulSets get their claims, claims are bound to volumes, owned objects follow their owners,
    /// and namespaces finish deleting. Every change happens at once and goes through the same storage, so
    /// watches see it. Unit tests drive these changes explicitly instead.
    /// </remarks>
    /// <param name="containerReady">
    /// Whether a container of a new pod passes its readiness probe, as the kubelet would find; by default
    /// every container is ready. A pod with an unready container stays running but not ready and gets an
    /// <c>Unhealthy</c> warning event.
    /// </param>
    /// <param name="containerLog">What a container of a new pod writes to its log; by default nothing.</param>
    public FakeKubernetesApi SimulateControllers(
        Func<V1Container, bool>? containerReady = null,
        Func<V1Container, string?>? containerLog = null)
    {
        lock (_lock)
        {
            _controllers = true;
            _containerReady = containerReady ?? (_ => true);
            _containerLog = containerLog ?? (_ => null);
            Reconcile();
        }

        return this;
    }

    private void ReconcileAfter(FakeKubernetesRequest request, FakeKubernetesResponse response)
    {
        if (_controllers && (int)response.Status < 400 &&
            request.Verb is "create" or "update" or "patch" or "delete" or "deletecollection")
            Reconcile();
    }

    private void Reconcile()
    {
        for (var pass = 0; pass < 32; pass++)
        {
            var before = _resourceVersion;
            CompleteNamespaceDeletions();
            CollectGarbage();
            foreach (var (key, deployment) in Stored("apps/v1", "deployments"))
                ReconcileDeployment(key, deployment);
            foreach (var (key, replicaSet) in Stored("apps/v1", "replicasets"))
                ReconcileReplicaSet(key, replicaSet);
            foreach (var (key, statefulSet) in Stored("apps/v1", "statefulsets"))
                ReconcileStatefulSet(key, statefulSet);
            BindClaims();
            if (_resourceVersion == before)
                return;
        }

        throw new InvalidOperationException("The simulated controllers did not settle.");
    }

    private void CompleteNamespaceDeletions()
    {
        foreach (var (key, _) in Stored("v1", "namespaces").Where(entry => Deleting(entry.Item)))
            CompleteNamespaceDeletion(key.Name);
    }

    /// <summary>Deletes objects whose every owner is gone, as the garbage collector does.</summary>
    private void CollectGarbage()
    {
        var uids = _objects.Values
            .Select(item => item["metadata"]?["uid"]?.GetValue<string>())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (key, item) in _objects.ToArray())
        {
            if (item["metadata"]?["ownerReferences"] is not JsonArray { Count: > 0 } owners ||
                owners.Any(owner => owner?["uid"]?.GetValue<string>() is { } uid && uids.Contains(uid)) ||
                !_objects.ContainsKey(key))
                continue;
            RequestDeletion(_types[(key.ApiVersion, key.Plural)], key, item);
        }
    }

    private void ReconcileDeployment(ObjectKey key, JsonObject deployment)
    {
        if (Deleting(deployment) || deployment["spec"]?["template"] is not JsonObject template)
            return;
        var name = key.Name;
        var uid = Uid(deployment);
        var replicas = Replicas(deployment);
        var hash = Hash(template);
        var replicaSetName = $"{name}-{hash}";
        var owned = Stored("apps/v1", "replicasets")
            .Where(entry => entry.Key.Namespace == key.Namespace && ControlledBy(entry.Item, uid))
            .ToArray();
        foreach (var (oldKey, old) in owned.Where(entry => entry.Key.Name != replicaSetName))
            RequestDeletion(Type("apps/v1", "replicasets"), oldKey, old);

        var replicaSetKey = new ObjectKey("apps/v1", "replicasets", key.Namespace, replicaSetName);
        var labels = Labels(template);
        labels[PodTemplateHashLabel] = hash;
        if (!_objects.TryGetValue(replicaSetKey, out var replicaSet))
        {
            var podTemplate = (JsonObject)template.DeepClone();
            Metadata(podTemplate)["labels"] = labels.DeepClone();
            var selector = deployment["spec"]?["selector"]?.DeepClone() as JsonObject ?? new JsonObject();
            var matchLabels = selector["matchLabels"] as JsonObject ?? new JsonObject();
            matchLabels[PodTemplateHashLabel] = hash;
            selector["matchLabels"] = matchLabels;
            if (Terminating(key.Namespace))
                return;
            replicaSet = Created(
                "apps/v1",
                "replicasets",
                key.Namespace,
                replicaSetName,
                labels,
                Owner("apps/v1", "Deployment", name, uid),
                new JsonObject
                {
                    ["replicas"] = replicas,
                    ["selector"] = selector,
                    ["template"] = podTemplate,
                });
        }
        else if (Replicas(replicaSet) != replicas)
        {
            var scaled = (JsonObject)replicaSet.DeepClone();
            scaled["spec"]!["replicas"] = replicas;
            replicaSet = Commit(
                Type("apps/v1", "replicasets"),
                replicaSetKey,
                replicaSet,
                scaled,
                CommitScope.Everything)!;
        }

        // The Deployment controller copies the annotations of the Deployment to its current ReplicaSet only.
        if (deployment["metadata"]?["annotations"] is JsonObject annotations && annotations.Any(item =>
                !JsonNode.DeepEquals(replicaSet["metadata"]?["annotations"]?[item.Key], item.Value)))
        {
            var annotated = (JsonObject)replicaSet.DeepClone();
            var target = Metadata(annotated)["annotations"] as JsonObject;
            if (target is null)
                Metadata(annotated)["annotations"] = target = new JsonObject();
            foreach (var (annotation, value) in annotations)
                target[annotation] = value?.DeepClone();
            replicaSet = Commit(
                Type("apps/v1", "replicasets"),
                replicaSetKey,
                replicaSet,
                annotated,
                CommitScope.Everything)!;
        }

        var ready = Count(replicaSet, "readyReplicas");
        var current
            = owned.Where(entry => entry.Key.Name != replicaSetName).Sum(entry => Count(entry.Item, "replicas")) +
            Count(replicaSet, "replicas");
        SetStatus(
            key,
            deployment,
            new JsonObject
            {
                ["observedGeneration"] = Generation(deployment),
                ["replicas"] = current,
                ["updatedReplicas"] = Count(replicaSet, "replicas"),
                ["readyReplicas"] = ready,
                ["availableReplicas"] = ready,
                ["conditions"] = new JsonArray(
                    Condition("Available", ready >= replicas, "MinimumReplicasAvailable"),
                    Condition("Progressing", true, "NewReplicaSetAvailable")),
            });
    }

    private void ReconcileReplicaSet(ObjectKey key, JsonObject replicaSet)
    {
        if (Deleting(replicaSet) || replicaSet["spec"]?["template"] is not JsonObject template)
            return;
        var uid = Uid(replicaSet);
        var replicas = Replicas(replicaSet);
        var pods = Pods(key.Namespace, uid).ToList();
        foreach (var (podKey, pod) in pods.Skip(replicas).ToArray())
        {
            RequestDeletion(Type("v1", "pods"), podKey, pod);
            pods.RemoveAll(entry => entry.Key == podKey);
        }

        while (pods.Count < replicas && !Terminating(key.Namespace))
        {
            var podName = $"{key.Name}-{Suffix()}";
            var pod = RunningPod(key.Namespace, podName, template, Owner("apps/v1", "ReplicaSet", key.Name, uid), null);
            pods.Add((new ObjectKey("v1", "pods", key.Namespace, podName), pod));
        }

        var ready = pods.Count(entry => PodReady(entry.Item));
        SetStatus(
            key,
            replicaSet,
            new JsonObject
            {
                ["observedGeneration"] = Generation(replicaSet),
                ["replicas"] = pods.Count,
                ["fullyLabeledReplicas"] = pods.Count,
                ["readyReplicas"] = ready,
                ["availableReplicas"] = ready,
            });
    }

    private void ReconcileStatefulSet(ObjectKey key, JsonObject statefulSet)
    {
        if (Deleting(statefulSet) || statefulSet["spec"]?["template"] is not JsonObject template)
            return;
        var name = key.Name;
        var uid = Uid(statefulSet);
        var replicas = Replicas(statefulSet);
        var revision = $"{name}-{Hash(template)}";
        foreach (var (podKey, pod) in Pods(key.Namespace, uid).ToArray())
        {
            var outdated = Labels(pod)[RevisionHashLabel]?.GetValue<string>() != revision;
            if (Ordinal(name, podKey.Name) is not { } ordinal || ordinal >= replicas || outdated)
                RequestDeletion(Type("v1", "pods"), podKey, pod);
        }

        for (var ordinal = 0; ordinal < replicas && !Terminating(key.Namespace); ordinal++)
        {
            var podName = $"{name}-{ordinal}";
            var podTemplate = (JsonObject)template.DeepClone();
            var podSpec = podTemplate["spec"] as JsonObject ?? new JsonObject();
            podTemplate["spec"] = podSpec;
            foreach (var claimTemplate in statefulSet["spec"]?["volumeClaimTemplates"]?.AsArray() ?? [])
            {
                var volume = claimTemplate!["metadata"]?["name"]?.GetValue<string>();
                var claimName = $"{volume}-{podName}";
                EnsureClaim(key.Namespace, claimName, claimTemplate.AsObject(), statefulSet);
                var volumes = podSpec["volumes"] as JsonArray ?? new JsonArray();
                volumes.Add(
                    new JsonObject
                    {
                        ["name"] = volume,
                        ["persistentVolumeClaim"] = new JsonObject { ["claimName"] = claimName },
                    });
                podSpec["volumes"] = volumes;
            }

            if (_objects.ContainsKey(new ObjectKey("v1", "pods", key.Namespace, podName)))
                continue;
            var labels = new JsonObject { [RevisionHashLabel] = revision, [PodNameLabel] = podName };
            RunningPod(key.Namespace, podName, podTemplate, Owner("apps/v1", "StatefulSet", name, uid), labels);
        }

        var pods = Pods(key.Namespace, uid).ToArray();
        var updated = pods.Count(entry => Labels(entry.Item)[RevisionHashLabel]?.GetValue<string>() == revision);
        var settled = updated == replicas && pods.Length == replicas;
        var ready = pods.Count(entry => PodReady(entry.Item));
        var previous = statefulSet["status"]?["currentRevision"]?.GetValue<string>();
        SetStatus(
            key,
            statefulSet,
            new JsonObject
            {
                ["observedGeneration"] = Generation(statefulSet),
                ["replicas"] = pods.Length,
                ["readyReplicas"] = ready,
                ["availableReplicas"] = ready,
                ["currentReplicas"] = settled ? updated : pods.Length - updated,
                ["updatedReplicas"] = updated,
                ["currentRevision"] = settled || previous is null ? revision : previous,
                ["updateRevision"] = revision,
                ["collisionCount"] = 0,
            });
    }

    private void EnsureClaim(
        string ns,
        string name,
        JsonObject claimTemplate,
        JsonObject statefulSet)
    {
        if (_objects.ContainsKey(new ObjectKey("v1", "persistentvolumeclaims", ns, name)))
            return;
        var labels = Labels(claimTemplate);
        foreach (var (label, value) in statefulSet["spec"]?["selector"]?["matchLabels"]?.AsObject() ?? [])
            labels[label] = value?.DeepClone();
        // With the Delete retention policy the controller makes the StatefulSet own its claims.
        var owner
            = statefulSet["spec"]?["persistentVolumeClaimRetentionPolicy"]?["whenDeleted"]?.GetValue<string>() ==
            "Delete"
                ? Owner("apps/v1", "StatefulSet", Metadata(statefulSet)["name"]!.GetValue<string>(), Uid(statefulSet))
                : null;
        Created(
            "v1",
            "persistentvolumeclaims",
            ns,
            name,
            labels,
            owner,
            claimTemplate["spec"]?.DeepClone() as JsonObject ?? []);
    }

    /// <summary>Binds pending claims to new volumes and deletes released volumes, as dynamic provisioning does.</summary>
    private void BindClaims()
    {
        var claims = Stored("v1", "persistentvolumeclaims").ToArray();
        foreach (var (key, claim) in claims)
        {
            if (Deleting(claim) || claim["status"]?["phase"]?.GetValue<string>() == "Bound")
                continue;
            var volumeName = $"pvc-{Uid(claim)}";
            var spec = claim["spec"] as JsonObject ?? new JsonObject();
            var storage = spec["resources"]?["requests"]?["storage"]?.DeepClone() ?? "1Gi";
            var accessModes = spec["accessModes"]?.DeepClone() ?? new JsonArray("ReadWriteOnce");
            var storageClass = spec["storageClassName"]?.GetValue<string>() ?? DefaultStorageClass();
            var volume = new JsonObject
            {
                ["apiVersion"] = "v1",
                ["kind"] = "PersistentVolume",
                ["metadata"] = new JsonObject
                {
                    ["name"] = volumeName,
                    ["uid"] = Guid.NewGuid().ToString(),
                    ["creationTimestamp"] = Timestamp(),
                },
                ["spec"] = new JsonObject
                {
                    ["capacity"] = new JsonObject { ["storage"] = storage.DeepClone() },
                    ["accessModes"] = accessModes.DeepClone(),
                    ["persistentVolumeReclaimPolicy"] = "Delete",
                    ["storageClassName"] = storageClass,
                    ["claimRef"] = new JsonObject
                    {
                        ["kind"] = "PersistentVolumeClaim",
                        ["namespace"] = key.Namespace,
                        ["name"] = key.Name,
                        ["uid"] = Uid(claim),
                    },
                },
                ["status"] = new JsonObject { ["phase"] = "Bound" },
            };
            var volumeKey = new ObjectKey("v1", "persistentvolumes", "", volumeName);
            if (!_objects.ContainsKey(volumeKey))
            {
                ApplyDefaults(Type("v1", "persistentvolumes"), volume);
                Metadata(volume)["generation"] = 1;
                Store(Type("v1", "persistentvolumes"), volumeKey, volume, previous: null);
            }

            var bound = (JsonObject)claim.DeepClone();
            var boundSpec = bound["spec"] as JsonObject ?? new JsonObject();
            boundSpec["volumeName"] = volumeName;
            if (storageClass is not null)
                boundSpec["storageClassName"] = storageClass;
            bound["spec"] = boundSpec;
            bound["status"] = new JsonObject
            {
                ["phase"] = "Bound",
                ["accessModes"] = accessModes.DeepClone(),
                ["capacity"] = new JsonObject { ["storage"] = storage.DeepClone() },
            };
            Commit(Type("v1", "persistentvolumeclaims"), key, claim, bound, CommitScope.Everything);
        }

        var claimUids = Stored("v1", "persistentvolumeclaims")
            .Select(entry => Uid(entry.Item))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (key, volume) in Stored("v1", "persistentvolumes"))
        {
            if (volume["spec"]?["claimRef"]?["uid"]?.GetValue<string>() is { } claimUid &&
                !claimUids.Contains(claimUid) &&
                volume["spec"]?["persistentVolumeReclaimPolicy"]?.GetValue<string>() == "Delete")
                RequestDeletion(Type("v1", "persistentvolumes"), key, volume);
        }
    }

    private string? DefaultStorageClass() => Stored("storage.k8s.io/v1", "storageclasses")
        .Where(entry => entry.Item["metadata"]?["annotations"]?["storageclass.kubernetes.io/is-default-class"]
            ?.GetValue<string>() == "true")
        .Select(entry => entry.Key.Name)
        .FirstOrDefault();

    private JsonObject RunningPod(
        string ns,
        string name,
        JsonObject template,
        JsonObject owner,
        JsonObject? extraLabels)
    {
        var labels = Labels(template);
        foreach (var (label, value) in extraLabels ?? [])
            labels[label] = value?.DeepClone();
        var spec = template["spec"]?.DeepClone() as JsonObject ?? new JsonObject();
        spec["nodeName"] = "fake-node";
        var started = Timestamp();
        var containers = (spec["containers"] as JsonArray ?? []).Select(container => new JsonObject
            {
                ["name"] = container?["name"]?.DeepClone(),
                ["image"] = container?["image"]?.DeepClone(),
                ["imageID"] = $"fake://{container?["image"]?.GetValue<string>()}",
                ["ready"] = _containerReady(KubernetesJson.Deserialize<V1Container>(container!.ToJsonString())),
                ["started"] = true,
                ["restartCount"] = 0,
                ["state"] = new JsonObject { ["running"] = new JsonObject { ["startedAt"] = started } },
            })
            .ToArray();
        var ready = containers.All(container => container["ready"]!.GetValue<bool>());
        var log = string.Concat(
            (spec["containers"] as JsonArray ?? []).Select(container =>
                _containerLog(KubernetesJson.Deserialize<V1Container>(container!.ToJsonString()))));
        if (log.Length > 0)
            _podLogs[(ns, name)] = log;
        var address = $"10.42.{_podAddresses / 250}.{_podAddresses % 250 + 1}";
        _podAddresses++;
        var status = new JsonObject
        {
            ["phase"] = "Running",
            ["hostIP"] = "10.0.0.2",
            ["podIP"] = address,
            ["podIPs"] = new JsonArray(new JsonObject { ["ip"] = address }),
            ["startTime"] = started,
            ["conditions"] = new JsonArray(
                Condition("Initialized", true, null),
                Condition("Ready", ready, ready ? null : "ContainersNotReady"),
                Condition("ContainersReady", ready, ready ? null : "ContainersNotReady"),
                Condition("PodScheduled", true, null)),
            ["containerStatuses"] = new JsonArray(containers.Cast<JsonNode>().ToArray()),
        };
        var pod = Created(
            "v1",
            "pods",
            ns,
            name,
            labels,
            owner,
            spec,
            template["metadata"]?["annotations"] as JsonObject,
            status);
        if (!ready)
            Warn(pod, "Unhealthy", "Readiness probe failed: HTTP probe failed with statuscode: 404");
        return pod;
    }

    /// <summary>Records a warning event about the object, as the kubelet does for a failing probe.</summary>
    private void Warn(
        JsonObject involved,
        string reason,
        string message)
    {
        var metadata = Metadata(involved);
        var ns = metadata["namespace"]!.GetValue<string>();
        var name = $"{metadata["name"]!.GetValue<string>()}.{Guid.NewGuid():N}";
        var now = Timestamp();
        var type = Type("v1", "events");
        var item = new JsonObject
        {
            ["apiVersion"] = "v1",
            ["kind"] = "Event",
            ["metadata"] = new JsonObject
            {
                ["name"] = name,
                ["namespace"] = ns,
                ["uid"] = Guid.NewGuid().ToString(),
                ["creationTimestamp"] = now,
            },
            ["involvedObject"] = new JsonObject
            {
                ["apiVersion"] = involved["apiVersion"]?.DeepClone(),
                ["kind"] = involved["kind"]?.DeepClone(),
                ["name"] = metadata["name"]?.DeepClone(),
                ["namespace"] = ns,
                ["uid"] = metadata["uid"]?.DeepClone(),
            },
            ["reason"] = reason,
            ["message"] = message,
            ["type"] = "Warning",
            ["count"] = 1,
            ["firstTimestamp"] = now,
            ["lastTimestamp"] = now,
            ["source"] = new JsonObject { ["component"] = "kubelet", ["host"] = "fake-node" },
        };
        Store(type, new ObjectKey("v1", "events", ns, name), item, previous: null);
    }

    private static bool PodReady(JsonObject pod) => pod["status"]?["conditions"] is JsonArray conditions &&
        conditions.Any(condition => condition?["type"]?.GetValue<string>() == "Ready" &&
            condition["status"]?.GetValue<string>() == "True");

    private JsonObject Created(
        string apiVersion,
        string plural,
        string ns,
        string name,
        JsonObject labels,
        JsonObject? owner,
        JsonObject spec,
        JsonObject? annotations = null,
        JsonObject? status = null)
    {
        var type = Type(apiVersion, plural);
        var item = new JsonObject
        {
            ["apiVersion"] = type.ApiVersion,
            ["kind"] = type.Kind,
            ["metadata"] = new JsonObject
            {
                ["name"] = name,
                ["namespace"] = ns,
                ["uid"] = Guid.NewGuid().ToString(),
                ["creationTimestamp"] = Timestamp(),
                ["labels"] = labels.DeepClone(),
            },
            ["spec"] = spec,
        };
        if (owner is not null)
            Metadata(item)["ownerReferences"] = new JsonArray(owner);
        if (annotations is not null)
            Metadata(item)["annotations"] = annotations.DeepClone();
        if (status is not null)
            item["status"] = status;
        ApplyDefaults(type, item);
        if (type.HasStatus)
            Metadata(item)["generation"] = 1;
        return Store(type, new ObjectKey(type.ApiVersion, type.Plural, ns, name), item, previous: null);
    }

    private void SetStatus(
        ObjectKey key,
        JsonObject existing,
        JsonObject status)
    {
        var current = _objects.GetValueOrDefault(key) ?? existing;
        var next = (JsonObject)current.DeepClone();
        next["status"] = status;
        Commit(_types[(key.ApiVersion, key.Plural)], key, current, next, CommitScope.Everything);
    }

    private (ObjectKey Key, JsonObject Item)[] Stored(string apiVersion, string plural) => _objects
        .Where(entry => entry.Key.ApiVersion == apiVersion && entry.Key.Plural == plural)
        .OrderBy(entry => $"{entry.Key.Namespace}/{entry.Key.Name}", StringComparer.Ordinal)
        .Select(entry => (entry.Key, entry.Value))
        .ToArray();

    private IEnumerable<(ObjectKey Key, JsonObject Item)> Pods(string ns, string ownerUid) => Stored("v1", "pods")
        .Where(entry => entry.Key.Namespace == ns && ControlledBy(entry.Item, ownerUid) && !Deleting(entry.Item));

    private static bool ControlledBy(JsonObject item, string ownerUid) =>
        item["metadata"]?["ownerReferences"] is JsonArray owners && owners.Any(owner =>
            owner?["controller"]?.GetValue<bool>() == true && owner["uid"]?.GetValue<string>() == ownerUid);

    private static JsonObject Owner(
        string apiVersion,
        string kind,
        string name,
        string uid) => new()
    {
        ["apiVersion"] = apiVersion,
        ["kind"] = kind,
        ["name"] = name,
        ["uid"] = uid,
        ["controller"] = true,
        ["blockOwnerDeletion"] = true,
    };

    private static JsonObject Condition(
        string type,
        bool status,
        string? reason)
    {
        var condition = new JsonObject { ["type"] = type, ["status"] = status ? "True" : "False" };
        if (reason is not null)
            condition["reason"] = reason;
        return condition;
    }

    private static JsonObject Labels(JsonObject item) =>
        item["metadata"]?["labels"]?.DeepClone() as JsonObject ?? new JsonObject();

    private static bool Deleting(JsonObject item) => item["metadata"]?["deletionTimestamp"] is not null;

    private static string Uid(JsonObject item) => item["metadata"]?["uid"]?.GetValue<string>() ?? "";

    private static long Generation(JsonObject item) => Number(item["metadata"]?["generation"]) ?? 1;

    private static int Replicas(JsonObject item) => (int)(Number(item["spec"]?["replicas"]) ?? 1);

    private static int Count(JsonObject item, string field) => (int)(Number(item["status"]?[field]) ?? 0);

    private static long? Number(JsonNode? value) => value is null
        ? null
        : long.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static int? Ordinal(string statefulSet, string pod) =>
        pod.StartsWith(statefulSet + "-", StringComparison.Ordinal) && int.TryParse(
            pod.AsSpan(statefulSet.Length + 1),
            out var ordinal)
            ? ordinal
            : null;

    private static string Hash(JsonObject template)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(template.ToJsonString()));
        return new string(digest.Take(10).Select(value => NameAlphabet[value % NameAlphabet.Length]).ToArray());
    }

    private static string Suffix() => new(
        Enumerable.Range(0, 5)
            .Select(_ => NameAlphabet[RandomNumberGenerator.GetInt32(NameAlphabet.Length)])
            .ToArray());
}
