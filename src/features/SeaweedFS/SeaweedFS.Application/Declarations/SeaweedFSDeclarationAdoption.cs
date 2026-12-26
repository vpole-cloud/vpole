// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.StorageProfiles.Contracts;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSDeclarations;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSPlanning;

namespace Pole.Features.SeaweedFS.Application.Declarations;

/// <summary>An existing instance is adopted only when every immutable fact already matches its declaration.</summary>
internal sealed class SeaweedFSDeclarationAdoption(
    SeaweedFSDeclarationPlanner planner,
    SeaweedFSDeclarationReferences referencePreparation,
    LoadIsolationScopePlanningSnapshot loadScope,
    ResolveDeploymentTargetPlanningSnapshot loadTarget,
    SelectPlacementCompute selectCompute,
    SelectPlacementStorage selectStorage
)
{
    public async Task<PreviewLifecycleAdoptionOutcome> PreviewAdoptionAsync(
        PreviewLifecycleAdoptionRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var references = await referencePreparation.ReadPreviewReferencesAsync(
            new ReadPreviewReferencesRequest(request.TenantId, request.Declaration, request.References),
            session,
            ct);
        if (references is DeclarationReadBlocked blocked)
            return blocked;
        var accepted = ((GitPreviewReferencesSnapshot)references.Value).References;
        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(request.Declaration.Spec);

        string? Reference(ResourceAddress address) => accepted.SingleOrDefault(item => item.Address == address)
            ?.ResourceId;

        var groupId = Reference(new ResourceAddress("ResourceGroup", spec.ResourceGroup));
        var scopeId = spec.Placement.IsolationScope is { } scopeName
            ? Reference(new ResourceAddress("IsolationScope", scopeName))
            : null;
        if (groupId is null || (spec.Placement.IsolationScope is not null && scopeId is null))
            return Blocked(SeaweedFSDeclarationError.IsolationScopeUnavailable);
        if (await loadScope(new IsolationScopePlanningRequest(request.TenantId, groupId, scopeId), session, ct) is not
            IsolationScopePlanningSnapshot scope)
            return Blocked(SeaweedFSDeclarationError.IsolationScopeUnavailable);
        var postgresId = spec.Metadata is { } metadata ? Reference(PostgresAddress(metadata)) : null;
        if (spec.Metadata is not null && postgresId is null)
            return Blocked(SeaweedFSDeclarationError.MetadataPostgresUnavailable);

        var current = await planner.ReadCurrentAsync(
            new ReadCurrentDeclarationRequest(request.TenantId, request.Declaration.Address),
            session,
            ct);
        if (current is DeclarationReadBlocked unavailable)
            return unavailable;
        if (current is not CurrentDeclaration found || found.ResourceId != request.ResourceId)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        var placement = await referencePreparation.LoadCurrentPlacementAsync(
            request.TenantId,
            request.Declaration.Address.Name,
            session,
            ct);
        if (await loadTarget(
                new DeploymentTargetPlanningRequest(
                    request.TenantId,
                    ResourceType,
                    scope.IsolationScopeId,
                    Reference(new ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget))!,
                    DeploymentTargetRequiredCapabilities.None,
                    placement is { Runs: true }),
                session,
                ct) is not DeploymentTargetPlanningSnapshot target)
            return Blocked(SeaweedFSDeclarationError.DeploymentTargetUnavailable);
        if (await selectCompute(
                new PlacementProfileSelection(
                    request.TenantId,
                    ResourceType,
                    Reference(new ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile))!,
                    target.Target.Id,
                    placement),
                ct) is not ResourceDeploymentComputeConfiguration compute)
            return Blocked(SeaweedFSDeclarationError.ComputeProfileUnavailable);
        if (await selectStorage(
                new PlacementProfileSelection(
                    request.TenantId,
                    ResourceType,
                    Reference(new ResourceAddress("StorageProfile", spec.Storage.Profile))!,
                    target.Target.Id,
                    placement),
                spec.Storage.SizeGb,
                ct) is not SelectedPlacementStorage storage)
            return Blocked(SeaweedFSDeclarationError.StorageProfileUnavailable);

        var desired = Project(
            DeclarationPhase.Configure,
            Identity(
                scope.ResourceGroupId,
                scope.IsolationScopeId,
                target.Target.Id,
                spec.DomainMode,
                spec.Storage.SizeGb,
                storage.Configuration,
                postgresId,
                compute),
            spec.Tags);
        if (!JsonElement.DeepEquals(found.Projection.Identity, desired.Identity))
            return new DeclarationReadBlocked(new DeclarationReplacementRequired());

        return new GitLifecycleAdoptionPreview(
            found,
            desired with
            {
                Dependencies = new DeclarationVersionToken(
                [
                    new DeclarationDocumentVersion(
                        ResourceGroupVersionKeys.Revision(scope.ResourceGroupId),
                        scope.ResourceGroupRevision),
                    new DeclarationDocumentVersion(
                        ResourceGroupVersionKeys.IsolationScopeRevision(scope.IsolationScopeId),
                        scope.ScopeRevision),
                    .. accepted.SelectMany(item => item.Version?.Documents ?? []),
                ]),
            },
            accepted);
    }
}
