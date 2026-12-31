// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using static Pole.Features.WebServices.Application.Declarations.WebServiceDeclarationRules;

namespace Pole.Features.WebServices.Application.Declarations;

internal static class WebServicePlanning
{
    internal static DeclarationProjection Project(
        WebServiceSpec spec,
        IEnumerable<string> tags,
        string exposure,
        PlanningPlacement placement,
        PlanningCompute compute,
        PlanningIngress? ingress) => new(
        DeclarationJson.Write(
            placement with
            {
                SourceBuildConfigurationId = spec.Image.SourceBuildConfigurationId,
            }),
        DeclarationJson.Write(
            new
            {
                image = ImageProjection(spec.Image),
                ports = spec.Config.PortMappings.OrderBy(port => port.Name, StringComparer.Ordinal).ToArray(),
                environment = spec.Config.EnvironmentVariables,
                secretEnvironment = spec.Config.SecretEnvironmentReferences,
                connectionEnvironment = spec.Config.ConnectionEnvironmentReferences,
                // The stored kinds of a probe are subtypes, whose values JSON would leave out.
                probes = spec.Probes.ToDto(),
                autoscaling = spec.Autoscaling,
                internetAccess = spec.InternetAccess,
                metrics = spec.Metrics,
                command = spec.Command?.Values,
                args = spec.Args?.Values,
                userId = spec.UserId,
                tags = tags.Select(tag => tag.Trim()).Distinct().Order(StringComparer.Ordinal).ToArray(),
                exposure,
                ingress,
                compute,
            }));

    internal static JsonElement ImageProjection(WebServiceImage image) => image switch
    {
        ImageInfo direct => DeclarationJson.Write(new { direct.Server, direct.Name, direct.Tag }),
        PendingSourceBuildImage or DeliveredSourceBuildImage => DeclarationJson.Write(
            new { sourceBuildConfigurationId = image.SourceBuildConfigurationId }),
        UnboundSourceBuildImage => DeclarationJson.Write(new { awaitingConfiguration = true }),
    };

    internal static PlanningIngress? IngressProjection(ResourceDeploymentIngressConfiguration? ingress) =>
        ingress is null
            ? null
            : new PlanningIngress(ingress.IngressClassName, ingress.ClusterIssuerName, ingress.PublicBaseDomain);

    /// <summary>A service that is public already keeps its settings, so newer ones of the cluster are no difference.</summary>
    internal static PlanningIngress? DesiredIngress(
        WebServiceDeclaration spec,
        DeploymentTargetLookupDto target,
        ResourceDeploymentPlanningItem? placement)
    {
        if (spec.Exposure != PublicExposure)
            return null;
        return IngressProjection(placement?.Ingress) ?? (target.WorkloadConfiguration.Ingress is { } ingress
            ? new PlanningIngress(ingress.IngressClassName, ingress.ClusterIssuerName, ingress.PublicBaseDomain)
            : null);
    }

    internal static DeclarationReadBlocked PlanningBlocked(WebServiceDeclarationError reason) =>
        new(new WebServiceDeclarationRejected(reason));

    /// <summary>A service that becomes public starts something new, so it is checked like a new workload.</summary>
    internal static bool AlreadyRuns(WebServiceDeclaration spec, ResourceDeploymentPlanningItem? placement) =>
        placement is { Runs: true } && (spec.Exposure != PublicExposure || placement.Ingress is not null);

    internal static DeploymentTargetRequiredCapabilities RequiredCapabilities(WebServiceDeclaration spec) =>
        spec.Exposure == PublicExposure
            ? DeploymentTargetRequiredCapabilities.PublicIngress
            : DeploymentTargetRequiredCapabilities.None;

    internal static DeclarationDocumentVersion[] DependencyVersions(WebServicePlanningDependencies dependencies) =>
    [
        new(
            ResourceGroupVersionKeys.Revision(dependencies.Scope.ResourceGroupId),
            dependencies.Scope.ResourceGroupRevision),
        new(
            ResourceGroupVersionKeys.IsolationScopeRevision(dependencies.Scope.IsolationScopeId),
            dependencies.Scope.ScopeRevision),
        new(DeploymentTargetVersionKeys.Revision(dependencies.Target.Target.Id), dependencies.Target.Target.Revision),
        new(
            DeploymentTargetVersionKeys.WorkloadConfiguration(dependencies.Target.Target.Id),
            dependencies.Target.Target.WorkloadConfiguration.Revision),
        .. (dependencies.Placements?.Items ?? []).Select(item => new DeclarationDocumentVersion(
            ResourceDeploymentVersionKeys.Revision(item.DeploymentId),
            item.Revision)),
        .. dependencies.BuildConfiguration is { } build
            ? new DeclarationDocumentVersion[]
                { new(SourceBuildConfigurationVersionKeys.Revision(build.Id), build.Revision) }
            : [],
        .. (dependencies.Connections?.Connections ?? []).SelectMany(item => new DeclarationDocumentVersion[]
        {
            new(ResourceConnectionPlanningVersion.RevisionDocumentId(item.ConnectionId), item.Revision),
            new(ConnectionReferenceFenceVersionKey(item.ConnectionId), item.ReferenceFence),
        }),
        .. (dependencies.Connections?.Destinations ?? []).Select(item => new DeclarationDocumentVersion(
            ResourceGroupVersionKeys.RegistrationReferenceFence(item.RegistrationId),
            item.ReferenceFence)),
        .. (dependencies.Secrets?.Secrets ?? []).SelectMany(item => new DeclarationDocumentVersion[]
        {
            new(SecretVersionKeys.Revision(item.SecretId), item.Revision),
            new(SecretVersionKeys.ReferenceFence(item.SecretId), item.ReferenceFence),
        }),
    ];

    internal static JsonElement ComputeProjection(ResourceDeploymentComputeConfiguration compute) =>
        DeclarationJson.Write(
            new
            {
                compute.Requests,
                compute.Limits,
                compute.Architecture,
                compute.RuntimeClassName,
                extendedResources = compute.ExtendedResources.OrderBy(item => item.Name, StringComparer.Ordinal),
                nodeSelector = compute.NodeSelector.OrderBy(item => item.Key, StringComparer.Ordinal),
                requiredNodeAffinity = compute.RequiredNodeAffinity
                    .Select(NormalizeTerm)
                    .OrderBy(item => DeclarationJson.Write(item).GetRawText(), StringComparer.Ordinal),
                preferredNodeAffinity = compute.PreferredNodeAffinity
                    .Select(item => item with { Term = NormalizeTerm(item.Term) })
                    .OrderBy(item => DeclarationJson.Write(item).GetRawText(), StringComparer.Ordinal),
                tolerations = compute.Tolerations
                    .OrderBy(item => item.Key, StringComparer.Ordinal)
                    .ThenBy(item => item.Operator)
                    .ThenBy(item => item.Value, StringComparer.Ordinal)
                    .ThenBy(item => item.Effect)
                    .ThenBy(item => item.TolerationSeconds),
            });

    internal static ResourceDeploymentNodeAffinityTerm NormalizeTerm(ResourceDeploymentNodeAffinityTerm term) => term
        with
        {
            Expressions = term.Expressions
                .Select(item => item with
                {
                    Values = item.Values.Order(StringComparer.Ordinal).ToImmutableList(),
                })
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ThenBy(item => item.Operator)
                .ToImmutableList(),
        };

    internal static WebServiceSpec ToSpec(
        WebServiceDeclaration value,
        ImmutableDictionary<string, SecretEnvironmentReference> references,
        WebServiceSpec? previous,
        ImmutableDictionary<string, ConnectionEnvironmentReference>? connections = null,
        string? buildConfigurationId = null) => new(
        value.Image switch
        {
            // A projection leaves out the registry access, which the command settles.
            DeclaredContainerImage image => new ImageInfo(image.Server, image.Name, image.Tag, SecretName: null),
            DeclaredSourceBuildImage when previous?.Image is { } prior &&
                prior.SourceBuildConfigurationId == buildConfigurationId &&
                prior is PendingSourceBuildImage or DeliveredSourceBuildImage => prior,
            DeclaredSourceBuildImage => WebServiceImageFactory.Pending(buildConfigurationId!),
        },
        new WebServiceConfig
        {
            EnvironmentVariables = value.Environment,
            PortMappings = value.Ports
                .Select(port => new PortMapping(port.ServicePort, port.TargetPort, port.Protocol, port.Name))
                .ToImmutableList(),
            ConnectionEnvironmentReferences = connections ?? previous?.Config.ConnectionEnvironmentReferences ??
                ImmutableDictionary<string, ConnectionEnvironmentReference>.Empty,
            SecretEnvironmentReferences = references,
        },
        value.Autoscaling?.ToDomain(),
        value.Probes.ToDomain(),
        value.InternetAccess,
        value.Metrics?.ToDomain(),
        value.Command is null ? null : new ProcessArguments(value.Command),
        value.Args is null ? null : new ProcessArguments(value.Args),
        value.UserId);

    internal static GitPreviewResolvedReference? PreviewReference(
        IReadOnlyList<GitPreviewResolvedReference> references,
        ResourceAddress address) => references.SingleOrDefault(item => item.Address == address);

    private static string ManagedVersionKey(string id, string hash) => $"WebService/{id}/Managed/{hash}";

    internal static DeclarationDocumentVersion[] LifecycleVersions(
        WebService current,
        IReadOnlyList<ResourceDeploymentPlanningItem> placements) =>
    [
        new(WebServiceDeclarations.VersionKey(current.Id), current.Revision),
        new(DeclarationVersionKeys.PlanningFence(WebServiceDeclarations.Kind, current.Id), current.PlanningFence),
        new(ManagedVersionKey(current.Id, LifecycleConfigurationHash(current, placements)), 0),
        .. placements.SelectMany(item => LifecyclePlacementVersions(
            item,
            current.Lifecycle is DeletingWebServiceLifecycle)),
    ];

    internal static string LifecycleConfigurationHash(
        WebService current,
        IReadOnlyList<ResourceDeploymentPlanningItem> placements)
    {
        var value = new
        {
            current.ResourceGroupId,
            current.IsolationScopeId,
            current.DeclaredPlacement,
            image = ImageProjection(current.Spec.Image),
            ports = current.Spec.Config.PortMappings.OrderBy(item => item.Name, StringComparer.Ordinal),
            environment = current.Spec
                .Config
                .EnvironmentVariables
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            secrets = current.Spec
                .Config
                .SecretEnvironmentReferences
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            connections = current.Spec
                .Config
                .ConnectionEnvironmentReferences
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            probes = current.Spec.Probes.ToDto(),
            current.Spec.Autoscaling,
            current.Spec.InternetAccess,
            current.Spec.Metrics,
            command = current.Spec.Command?.Values,
            args = current.Spec.Args?.Values,
            current.Spec.UserId,
            tags = current.Tags.Order(StringComparer.Ordinal),
            current.Exposure.Mode,
            lifecycle = current.Lifecycle.GetType().Name,
            placements = placements.OrderBy(item => item.DeploymentId, StringComparer.Ordinal)
                .Select(item => new
                {
                    item.DeploymentId,
                    item.ResourceGroupId,
                    item.IsolationScopeId,
                    item.DeploymentTargetId,
                    item.FixedReplicas,
                    compute = ComputeProjection(item.Compute),
                    ingress = IngressProjection(item.Ingress),
                }),
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    }

    internal static IReadOnlyList<DeclarationDocumentVersion> LifecyclePlacementVersions(
        ResourceDeploymentPlanningItem item,
        bool deleting)
    {
        if (!deleting || item.State != ResourceDeploymentPlanningState.Deleting)
            return
            [
                new DeclarationDocumentVersion(
                    ResourceDeploymentVersionKeys.DesiredGeneration(item.DeploymentId),
                    item.DesiredGeneration),
                new DeclarationDocumentVersion(
                    ResourceDeploymentVersionKeys.ResourceRevision(item.DeploymentId),
                    item.ResourceRevision),
            ];
        var intent = new
        {
            item.ResourceGroupId,
            item.IsolationScopeId,
            item.DeploymentTargetId,
            item.FixedReplicas,
            item.Compute.ComputeProfileId,
            compute = ComputeProjection(item.Compute),
            item.Storage,
            ingress = item.Ingress is { } ingress
                ? new
                {
                    ingress.IngressClassName,
                    ingress.ClusterIssuerName,
                    ingress.PublicBaseDomain,
                    hostnames = ingress.Hostnames.Order(StringComparer.Ordinal),
                }
                : null,
            item.DeploymentTargetConfigurationRevision,
            item.DesiredGeneration,
            item.ResourceRevision,
        };
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(intent)));
        return
        [
            new DeclarationDocumentVersion(
                ResourceDeploymentVersionKeys.DeleteIntent(item.DeploymentId, hash),
                item.DesiredGeneration),
        ];
    }

    internal static bool SameLifecycleVersions(
        IEnumerable<DeclarationDocumentVersion> current,
        IEnumerable<DeclarationDocumentVersion> expected) => current
        .OrderBy(item => item.DocumentId, StringComparer.Ordinal)
        .SequenceEqual(expected.OrderBy(item => item.DocumentId, StringComparer.Ordinal));

    private static string ConnectionReferenceFenceVersionKey(string id) =>
        $"{ResourceConnectionPlanningVersion.RevisionDocumentId(id)}/ReferenceFence";

    internal sealed record PlanningPlacement(
        string ResourceGroupId,
        string IsolationScopeId,
        string DeploymentTargetId,
        string? SourceBuildConfigurationId = null
    );

    internal sealed record PlanningCompute(
        string ProfileId,
        int Replicas,
        JsonElement Resolution
    );

    internal sealed record PlanningIngress(
        string ClassName,
        string ClusterIssuer,
        string? PublicBaseDomain
    );
}

internal sealed record WebServicePlanningDependencies(
    WebService? Current,
    IsolationScopePlanningSnapshot Scope,
    DeploymentTargetPlanningSnapshot Target,
    ResourceDeploymentComputeConfiguration Compute,
    ResourceDeploymentPlanningSnapshot? Placements,
    ConsumerSecretPlanningSnapshot? Secrets,
    ImmutableDictionary<string, SecretEnvironmentReference> References,
    ResourceConnectionReferencePlanningSnapshot? Connections,
    ImmutableDictionary<string, ConnectionEnvironmentReference>? ConnectionReferences,
    string? BuildConfigurationId,
    SourceBuildConfigurationSnapshot? BuildConfiguration
);

internal union ReadWebServicePlanningOutcome(WebServicePlanningDependencies, DeclarationReadBlocked);

internal sealed record WebServicePlanningInput(
    string TenantId,
    string ResourceId,
    CompiledDeclaration Declaration,
    DeclarationPhase Phase,
    Func<ResourceAddress, Task<string?>> Reference
);
