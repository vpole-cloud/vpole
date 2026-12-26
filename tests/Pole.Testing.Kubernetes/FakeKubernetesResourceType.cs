// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Testing.Kubernetes;

/// <summary>A REST resource served by <see cref="FakeKubernetesApi"/>.</summary>
/// <param name="Group">The API group; empty for the core group.</param>
/// <param name="Version">The API version within the group.</param>
/// <param name="Plural">The lowercase plural used in request paths.</param>
/// <param name="Kind">The object kind.</param>
/// <param name="Namespaced">Whether objects live in a namespace.</param>
/// <param name="HasStatus">
/// Whether the resource has a status subresource: writes to the main resource keep the stored
/// status, and spec changes increment <c>metadata.generation</c>.
/// </param>
/// <param name="BuiltIn">
/// Built-in resources accept updates without <c>metadata.resourceVersion</c>; custom resources reject them.
/// </param>
public sealed record FakeKubernetesResourceType(
    string Group,
    string Version,
    string Plural,
    string Kind,
    bool Namespaced,
    bool HasStatus,
    bool BuiltIn
)
{
    public string ApiVersion => Group.Length == 0 ? Version : $"{Group}/{Version}";

    internal bool HasScale => BuiltIn && Plural is "deployments" or "statefulsets" or "replicasets";

    /// <summary>
    /// Whether a delete that removes the object at once returns it; other built-in types return a Status.
    /// </summary>
    internal bool ReturnsDeletedObject =>
        !BuiltIn || Plural is "pods" or "services" or "serviceaccounts" or "persistentvolumeclaims"
            or "persistentvolumes" or "storageclasses";

    internal static IEnumerable<FakeKubernetesResourceType> BuiltIns()
    {
        static FakeKubernetesResourceType Type(
            string group,
            string version,
            string plural,
            string kind,
            bool namespaced = true,
            bool status = true) => new(group, version, plural, kind, namespaced, status, BuiltIn: true);

        yield return Type("", "v1", "namespaces", "Namespace", namespaced: false);
        yield return Type("", "v1", "nodes", "Node", namespaced: false);
        yield return Type("", "v1", "persistentvolumes", "PersistentVolume", namespaced: false);
        yield return Type("", "v1", "pods", "Pod");
        yield return Type("", "v1", "services", "Service");
        yield return Type("", "v1", "persistentvolumeclaims", "PersistentVolumeClaim");
        yield return Type("", "v1", "secrets", "Secret", status: false);
        yield return Type("", "v1", "configmaps", "ConfigMap", status: false);
        yield return Type("", "v1", "events", "Event", status: false);
        yield return Type("", "v1", "serviceaccounts", "ServiceAccount", status: false);
        yield return Type("", "v1", "endpoints", "Endpoints", status: false);
        yield return Type("apps", "v1", "deployments", "Deployment");
        yield return Type("apps", "v1", "statefulsets", "StatefulSet");
        yield return Type("apps", "v1", "replicasets", "ReplicaSet");
        yield return Type("apps", "v1", "daemonsets", "DaemonSet");
        yield return Type("batch", "v1", "jobs", "Job");
        yield return Type("batch", "v1", "cronjobs", "CronJob");
        yield return Type("autoscaling", "v2", "horizontalpodautoscalers", "HorizontalPodAutoscaler");
        yield return Type("networking.k8s.io", "v1", "networkpolicies", "NetworkPolicy", status: false);
        yield return Type("networking.k8s.io", "v1", "ingresses", "Ingress");
        yield return Type(
            "networking.k8s.io",
            "v1",
            "ingressclasses",
            "IngressClass",
            namespaced: false,
            status: false);
        yield return Type("discovery.k8s.io", "v1", "endpointslices", "EndpointSlice", status: false);
        yield return Type("storage.k8s.io", "v1", "storageclasses", "StorageClass", namespaced: false, status: false);
        yield return Type("policy", "v1", "poddisruptionbudgets", "PodDisruptionBudget");
        yield return Type("coordination.k8s.io", "v1", "leases", "Lease", status: false);
        yield return Type("rbac.authorization.k8s.io", "v1", "roles", "Role", status: false);
        yield return Type("rbac.authorization.k8s.io", "v1", "rolebindings", "RoleBinding", status: false);
        yield return Type(
            "rbac.authorization.k8s.io",
            "v1",
            "clusterroles",
            "ClusterRole",
            namespaced: false,
            status: false);
        yield return Type(
            "authorization.k8s.io",
            "v1",
            "selfsubjectaccessreviews",
            "SelfSubjectAccessReview",
            namespaced: false,
            status: false);
        yield return Type(
            "rbac.authorization.k8s.io",
            "v1",
            "clusterrolebindings",
            "ClusterRoleBinding",
            namespaced: false,
            status: false);
    }
}
