// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceGroups.Domain;

namespace Pole.Features.ResourceGroups.Application.Kubernetes;

public static class RuntimeCellNamespaceLabels
{
    public const string TenantId = "vpole.cloud/tenant-id";
    public const string ResourceGroupId = "vpole.cloud/resource-group-id";
    public const string IsolationScopeId = "vpole.cloud/isolation-scope-id";
    public const string RuntimeCellId = "vpole.cloud/runtime-cell-id";
    public const string DeploymentTargetId = "vpole.cloud/deployment-target-id";
}

public static class RuntimeCellNamespaceManifestBuilder
{
    private static IReadOnlySet<string> ReservedLabelKeys { get; } = new HashSet<string>(
        [
            RuntimeCellNamespaceLabels.TenantId,
            RuntimeCellNamespaceLabels.ResourceGroupId,
            RuntimeCellNamespaceLabels.IsolationScopeId,
            RuntimeCellNamespaceLabels.RuntimeCellId,
            RuntimeCellNamespaceLabels.DeploymentTargetId,
        ],
        StringComparer.Ordinal);

    /// <summary>Installation options must not replace ownership labels or relax Pod Security admission.</summary>
    internal static bool IsReservedLabelKey(string key) => ReservedLabelKeys.Contains(key) ||
        key.StartsWith(RestrictedPodSecurity.NamespaceLabelPrefix, StringComparison.Ordinal);

    public static V1Namespace Build(
        RuntimeCell runtimeCell,
        IReadOnlyDictionary<string, string>? additionalLabels = null)
    {
        ArgumentNullException.ThrowIfNull(runtimeCell);

        var labels = additionalLabels is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(additionalLabels, StringComparer.Ordinal);
        foreach (var (key, value) in ExpectedOwnershipLabels(runtimeCell))
            labels[key] = value;
        labels[RestrictedPodSecurity.EnforceLabel] = RestrictedPodSecurity.EnforceLevel;

        return new V1Namespace
        {
            ApiVersion = "v1",
            Kind = "Namespace",
            Metadata = new V1ObjectMeta
            {
                Name = runtimeCell.KubernetesNamespace,
                Labels = labels,
            },
        };
    }

    internal static Dictionary<string, string> ExpectedOwnershipLabels(RuntimeCell runtimeCell) =>
        new(StringComparer.Ordinal)
        {
            [RuntimeCellNamespaceLabels.TenantId] = runtimeCell.TenantId,
            [RuntimeCellNamespaceLabels.ResourceGroupId] = runtimeCell.ResourceGroupId,
            [RuntimeCellNamespaceLabels.IsolationScopeId] = runtimeCell.IsolationScopeId,
            [RuntimeCellNamespaceLabels.RuntimeCellId] = runtimeCell.Id,
            [RuntimeCellNamespaceLabels.DeploymentTargetId] = runtimeCell.DeploymentTargetId,
        };
}
