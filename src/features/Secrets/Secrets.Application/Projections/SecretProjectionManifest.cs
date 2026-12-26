// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Projections;

public static class SecretProjectionManifest
{
    public const string SecretIdLabel = PoleMetadataKeys.Prefix + "secret-id";
    public const string BindingIdLabel = PoleMetadataKeys.Prefix + "secret-binding-id";
    public const string VersionAnnotation = PoleMetadataKeys.Prefix + "secret-version";
    public const string RevisionAnnotation = PoleMetadataKeys.Prefix + "secret-revision";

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
                    [PoleMetadataKeys.TenantId] = projection.TenantId,
                    [PoleMetadataKeys.ResourceGroupId] = projection.ResourceGroupId,
                    [PoleMetadataKeys.IsolationScopeId] = projection.IsolationScopeId,
                    [SecretIdLabel] = projection.SecretId,
                    [BindingIdLabel] = projection.BindingId,
                    [PoleMetadataKeys.ResourceId] = projection.ConsumerId,
                    [PoleMetadataKeys.ResourceDeploymentId] = projection.DeploymentId,
                    [PoleMetadataKeys.RuntimeCellId] = projection.RuntimeCellId,
                    [PoleMetadataKeys.DeploymentTargetId] = projection.DeploymentTargetId,
                },
                Annotations = new Dictionary<string, string>
                {
                    [VersionAnnotation] = projection.DesiredVersion.ToString(CultureInfo.InvariantCulture),
                    [RevisionAnnotation] = projection.DesiredRevision.ToString(CultureInfo.InvariantCulture),
                    [PoleMetadataKeys.ResourceType] = projection.ConsumerType,
                },
            },
            Data = data,
        };
    }
}
