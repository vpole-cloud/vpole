// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     Label and annotation keys that several features write or select. A selector that does not match its writer opens or
///     closes access without an error, so both use these constants. A key of one feature is a constant of that feature,
///     built from <see cref="Prefix" />.
/// </summary>
public static class PoleMetadataKeys
{
    public const string Prefix = "vpole.cloud/";

    public const string TenantId = Prefix + "tenant-id";
    public const string ResourceGroupId = Prefix + "resource-group-id";
    public const string IsolationScopeId = Prefix + "isolation-scope-id";
    public const string RuntimeCellId = Prefix + "runtime-cell-id";
    public const string DeploymentTargetId = Prefix + "deployment-target-id";
    public const string ResourceType = Prefix + "resource-type";
    public const string ResourceId = Prefix + "resource-id";
    public const string ResourceName = Prefix + "resource-name";
    public const string ResourceDeploymentId = Prefix + "resource-deployment-id";

    /// <summary>
    ///     The placement generation that was applied. A workload controller carries it on itself, so a release that leaves
    ///     the pod template alone keeps its pods.
    /// </summary>
    public const string DeploymentGeneration = Prefix + "deployment-generation";

    /// <summary>
    ///     The release that was applied. It stands on the Deployment, and Kubernetes copies it to the ReplicaSet of the
    ///     current pod template. A ReplicaSet of an earlier template keeps the last release that used it.
    /// </summary>
    public const string ReleaseId = Prefix + "release-id";

    /// <summary>What a network policy of a resource deployment is for. Policies of connections and Private Access have none.</summary>
    public const string PolicyPurpose = Prefix + "policy-purpose";

    /// <summary>An annotation of a Service: the path of the Prometheus metrics on the pods behind it.</summary>
    public const string MetricsPath = Prefix + "metrics-path";

    public const string DeploymentRequestedAt = Prefix + "deployment-requested-at";
}
