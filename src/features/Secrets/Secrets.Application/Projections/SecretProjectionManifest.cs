// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using k8s.Models;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Projections;

public static class SecretProjectionManifest
{
    public static V1Secret Create(
        SecretProjection projection,
        SecretBinding binding,
        IReadOnlyDictionary<string, string> values)
    {
        var data = binding.KeyMappings.IsEmpty
            ? values.ToDictionary(x => x.Key, x => Encoding.UTF8.GetBytes(x.Value))
            : binding.KeyMappings.ToDictionary(x => x.Value, x => Encoding.UTF8.GetBytes(values[x.Key]));
        return new V1Secret
        {
            ApiVersion = "v1",
            Kind = "Secret",
            Type = projection.KubernetesType == KubernetesSecretType.BasicAuthentication
                ? "kubernetes.io/basic-auth"
                : "Opaque",
            Metadata = new V1ObjectMeta
            {
                Name = projection.KubernetesName,
                NamespaceProperty = projection.KubernetesNamespace,
                Labels = new Dictionary<string, string>
                {
                    ["vpole.cloud/tenant-id"] = projection.TenantId,
                    ["vpole.cloud/resource-group-id"] = projection.ResourceGroupId,
                    ["vpole.cloud/isolation-scope-id"] = projection.IsolationScopeId,
                    ["vpole.cloud/secret-id"] = projection.SecretId,
                    ["vpole.cloud/secret-binding-id"] = projection.BindingId,
                    ["vpole.cloud/resource-id"] = projection.ConsumerId,
                    ["vpole.cloud/resource-deployment-id"] = projection.DeploymentId,
                    ["vpole.cloud/runtime-cell-id"] = projection.RuntimeCellId,
                    ["vpole.cloud/deployment-target-id"] = projection.DeploymentTargetId,
                },
                Annotations = new Dictionary<string, string>
                {
                    ["vpole.cloud/secret-version"] = projection.DesiredVersion.ToString(CultureInfo.InvariantCulture),
                    ["vpole.cloud/secret-revision"] = projection.DesiredRevision.ToString(CultureInfo.InvariantCulture),
                    ["vpole.cloud/resource-type"] = projection.ConsumerType,
                },
            },
            Data = data,
        };
    }
}
