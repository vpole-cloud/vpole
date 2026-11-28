// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.SeaweedFS.Application.Declarations;

/// <summary>
/// Placement, topology, storage, metadata and compute are fixed for the lifetime of an instance, so they form its
/// identity. Only tags are managed configuration.
/// </summary>
internal sealed record SeaweedFSManagedIdentity(
    string ResourceGroupId,
    string IsolationScopeId,
    string DeploymentTargetId,
    string Mode,
    int StorageSizeGb,
    string StorageProfileId,
    ResourceDeploymentStorageConfiguration Storage,
    string? MetadataPostgresId,
    string ComputeProfileId,
    long ComputeProfileRevision,
    JsonElement Compute
);

internal sealed record SeaweedFSPlanningDependencies(
    SeaweedFSService? Current,
    IsolationScopePlanningSnapshot Scope,
    DeploymentTargetPlanningSnapshot Target,
    ComputeProfilePlanningSnapshot Compute,
    StorageProfilePlanningSnapshot Storage,
    string? MetadataPostgresId,
    ResourceDeploymentPlanningSnapshot? Placements
);

internal union ReadSeaweedFSPlanningOutcome(SeaweedFSPlanningDependencies, DeclarationReadBlocked);

internal static class SeaweedFSPlanning
{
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

    private static ResourceDeploymentNodeAffinityTerm NormalizeTerm(ResourceDeploymentNodeAffinityTerm term) => term
        with
        {
            Expressions = term.Expressions
                .Select(item => item with { Values = item.Values.Order(StringComparer.Ordinal).ToImmutableList() })
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ThenBy(item => item.Operator)
                .ToImmutableList(),
        };

    internal static SeaweedFSManagedIdentity Identity(
        string resourceGroupId,
        string isolationScopeId,
        string deploymentTargetId,
        SeaweedFSMode mode,
        int storageSizeGb,
        ResourceDeploymentStorageConfiguration storage,
        string? metadataPostgresId,
        ResourceDeploymentComputeConfiguration compute) => new(
        resourceGroupId,
        isolationScopeId,
        deploymentTargetId,
        mode.ToString(),
        storageSizeGb,
        storage.StorageProfileId,
        storage,
        metadataPostgresId,
        compute.ComputeProfileId,
        compute.ComputeProfileRevision,
        ComputeProjection(compute));

    internal static DeclarationProjection Project(
        DeclarationPhase phase,
        SeaweedFSManagedIdentity identity,
        IEnumerable<string> tags) => new(
        DeclarationJson.Write(identity),
        phase == DeclarationPhase.Prepare
            ? DeclarationJson.Write(new { })
            : DeclarationJson.Write(new { tags = tags.Order(StringComparer.Ordinal) }));

    internal static DeclarationDocumentVersion[] DependencyVersions(SeaweedFSPlanningDependencies dependencies) =>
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
        new(
            ComputeProfileVersionKeys.Policy(dependencies.Compute.Compute.ComputeProfileId),
            dependencies.Compute.PolicyRevision),
        new(
            StorageProfileVersionKeys.Policy(dependencies.Storage.Storage.ProfileId),
            dependencies.Storage.PolicyRevision),
        .. dependencies.Placements?.Items.Select(item => new DeclarationDocumentVersion(
            ResourceDeploymentVersionKeys.Revision(item.DeploymentId),
            item.Revision)) ?? [],
    ];

    internal static ResourceDeploymentStorageConfiguration StorageConfiguration(ResolvedStorageProfile storage) => new(
        storage.ProfileId,
        storage.ProfileRevision,
        storage.StorageClassName);

    internal static string? MetadataPostgresId(SeaweedFSService service) =>
        (service.Spec.Metadata as ExistingPostgresSeaweedFSMetadata)?.PostgresId;

    internal static int Replicas(SeaweedFSMode mode) => mode == SeaweedFSMode.Replicated ? 3 : 1;
}
