// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;
using static Pole.Features.WebServices.Application.Declarations.WebServiceDeclarations;
using static Pole.Features.WebServices.Application.Declarations.WebServicePlanning;

namespace Pole.Features.WebServices.Application.Declarations;

internal sealed class WebServiceDeclarationReferences(
    IMongoCollection<WebService> services,
    IGitOpsMutations git,
    MongoRunTransaction planningTransactions,
    LoadIsolationScopePlanningSnapshot loadPlanningScope,
    WebServicePlanningReader planningReader,
    SelectPlacementCompute selectCompute,
    ResolveDeploymentTargetPlanningSnapshot resolvePlanningTarget,
    ResolveNamedDeploymentTarget resolveTargetName,
    FindComputeProfileId findProfileId
)
{
    public async Task<PrepareDeclarationReferencesOutcome> PrepareReferencesAsync(
        GitOperationInput operation,
        CancellationToken cancellationToken)
    {
        var spec = DeclarationJson.Read<WebServiceDeclaration>(operation.Declaration.Spec);
        var targetAddress = new ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget);
        var profileAddress = new ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile);
        var pinned = await planningTransactions.InvokeOutcomeAsync<PlanningReferenceIds>(
            async (tx, ct) =>
            {
                var target = await git.ResolveAcceptedAsync(
                    new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, targetAddress),
                    tx.Session,
                    ct);
                var profile = await git.ResolveAcceptedAsync(
                    new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, profileAddress),
                    tx.Session,
                    ct);
                if (target is not null && profile is not null)
                    return tx.Commit(new PlanningReferenceIds(target, profile, Placement: null));

                var current = await services.Find(
                        tx.Session,
                        WebServiceFilters.ByTechnicalName(
                            operation.Context.TenantId,
                            operation.Declaration.Address.Name))
                    .FirstOrDefaultAsync(ct);
                var placement = await planningReader.LoadCurrentPlacementAsync(current, tx.Session, ct);
                return tx.Commit(new PlanningReferenceIds(target, profile, placement));
            },
            cancellationToken);

        var targetId = pinned.TargetId;
        if (targetId is null)
        {
            var found = await resolveTargetName(
                new NamedDeploymentTargetRequest(
                    operation.Context.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    targetAddress.Name,
                    AlreadyRuns(spec, pinned.Placement)),
                cancellationToken);
            if (found is not DeploymentTargetLookupDto target)
                return PlanningBlocked(
                    found is NamedDeploymentTargetAmbiguous
                        ? WebServiceDeclarationError.DeploymentTargetNameAmbiguous
                        : WebServiceDeclarationError.DeploymentTargetUnavailable);

            var result = await git.PinReferenceAsync(
                new PinGitReferenceRequest(
                    operation.Context,
                    operation.ResourceId,
                    new GitReferenceTarget(targetAddress, target.Id)),
                cancellationToken);
            if (result is StaleGitExecution stale)
                return stale;

            targetId = ((GitReferencePinned)result.Value).ResourceId;
        }

        // An accepted name keeps its ID for good, so only a profile that the placement may use is accepted.
        if (pinned.ProfileId is null)
        {
            if (await findProfileId(profileAddress.Name, cancellationToken) is not { } profileId || await selectCompute(
                    new PlacementProfileSelection(
                        operation.Context.TenantId,
                        ResourceType,
                        profileId,
                        targetId,
                        pinned.Placement),
                    cancellationToken) is PlacementProfileUnavailable)
                return PlanningBlocked(WebServiceDeclarationError.ComputeProfileUnavailable);

            var result = await git.PinReferenceAsync(
                new PinGitReferenceRequest(
                    operation.Context,
                    operation.ResourceId,
                    new GitReferenceTarget(profileAddress, profileId)),
                cancellationToken);
            if (result is StaleGitExecution stale)
                return stale;
        }

        return new DeclarationReferencesPrepared();
    }

    public async Task<ReadPreviewReferencesOutcome> ReadPreviewReferencesAsync(
        ReadPreviewReferencesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var spec = DeclarationJson.Read<WebServiceDeclaration>(request.Consumer.Spec);
        var groupAddress = new ResourceAddress("ResourceGroup", spec.ResourceGroup);
        var group = PreviewReference(request.References, groupAddress);
        if (group is null)
            return new DeclarationReadBlocked(new DeclarationReferenceUnavailable(groupAddress));

        var scopeAddress = spec.Placement.IsolationScope is { } scopeName
            ? new ResourceAddress("IsolationScope", scopeName)
            : new ResourceAddress("DefaultIsolationScope", spec.ResourceGroup);
        var scope = PreviewReference(request.References, scopeAddress);
        if (spec.Placement.IsolationScope is not null && scope is null)
            return new DeclarationReadBlocked(new DeclarationReferenceUnavailable(scopeAddress));

        var scopeRead = await loadPlanningScope(
            new IsolationScopePlanningRequest(request.TenantId, group.ResourceId, scope?.ResourceId),
            session,
            cancellationToken);
        if (scopeRead is IsolationScopePlanningSnapshot actualScope)
        {
            if (actualScope.IsDefault != spec.Placement.IsolationScope is null ||
                (spec.Placement.IsolationScope is { } expectedName && actualScope.Name != expectedName))
                return new DeclarationReadBlocked(new DeclarationReferenceUnavailable(scopeAddress));
            scope = new GitPreviewResolvedReference(
                scopeAddress,
                actualScope.IsolationScopeId,
                new DeclarationVersionToken(
                [
                    new DeclarationDocumentVersion(
                        ResourceGroupVersionKeys.Revision(actualScope.ResourceGroupId),
                        actualScope.ResourceGroupRevision),
                    new DeclarationDocumentVersion(
                        ResourceGroupVersionKeys.IsolationScopeRevision(actualScope.IsolationScopeId),
                        actualScope.ScopeRevision),
                ]));
        }
        else if (scope is not { State: GitPreviewReferenceState.Planned })
        {
            return PlanningBlocked(WebServiceDeclarationError.ResourceGroupUnavailable);
        }

        var current = await services.Find(
                session,
                WebServiceFilters.ByTechnicalName(request.TenantId, request.Consumer.Address.Name))
            .FirstOrDefaultAsync(cancellationToken);
        var placement = await planningReader.LoadCurrentPlacementAsync(current, session, cancellationToken);
        var targetAddress = new ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget);
        var targetId = PreviewReference(request.References, targetAddress)?.ResourceId ??
            (current?.DeclaredPlacement?.DeploymentTargetName == targetAddress.Name
                ? current.DeclaredPlacement.DeploymentTargetId
                : null);
        if (targetId is null)
        {
            if (await resolveTargetName(
                    new NamedDeploymentTargetRequest(
                        request.TenantId,
                        ResourceType,
                        targetAddress.Name,
                        AlreadyRuns(spec, placement)),
                    cancellationToken) is not DeploymentTargetLookupDto found)
                return PlanningBlocked(WebServiceDeclarationError.DeploymentTargetUnavailable);
            targetId = found.Id;
        }

        if (await resolvePlanningTarget(
                new DeploymentTargetPlanningRequest(
                    request.TenantId,
                    ResourceType,
                    scope.ResourceId,
                    targetId,
                    RequiredCapabilities(spec),
                    AlreadyRuns(spec, placement)),
                session,
                cancellationToken) is not DeploymentTargetPlanningSnapshot target)
            return PlanningBlocked(WebServiceDeclarationError.DeploymentTargetUnavailable);

        var computeAddress = new ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile);
        var computeId = PreviewReference(request.References, computeAddress)?.ResourceId ??
            (current?.DeclaredPlacement?.ComputeProfileName == computeAddress.Name
                ? current.DeclaredPlacement.ComputeProfileId
                : await findProfileId(computeAddress.Name, cancellationToken));
        if (computeId is null || await selectCompute(
                new PlacementProfileSelection(request.TenantId, ResourceType, computeId, targetId, placement),
                cancellationToken) is PlacementProfileUnavailable)
            return PlanningBlocked(WebServiceDeclarationError.ComputeProfileUnavailable);

        return new GitPreviewReferencesSnapshot(
        [
            scope,
            new GitPreviewResolvedReference(
                targetAddress,
                targetId,
                new DeclarationVersionToken(
                [
                    new DeclarationDocumentVersion(
                        DeploymentTargetVersionKeys.Revision(targetId),
                        target.Target.Revision),
                    new DeclarationDocumentVersion(
                        DeploymentTargetVersionKeys.WorkloadConfiguration(targetId),
                        target.Target.WorkloadConfiguration.Revision),
                ])),
            // A profile keeps its values for life, so an approved plan has no profile version to compare.
            new GitPreviewResolvedReference(computeAddress, computeId, new DeclarationVersionToken([])),
        ]);
    }

    private sealed record PlanningReferenceIds(
        string? TargetId,
        string? ProfileId,
        ResourceDeploymentPlanningItem? Placement
    );
}
