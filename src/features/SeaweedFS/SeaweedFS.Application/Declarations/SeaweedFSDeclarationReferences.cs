// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSDeclarations;

namespace Pole.Features.SeaweedFS.Application.Declarations;

internal sealed class SeaweedFSDeclarationReferences(
    IGitOpsMutations git,
    MongoRunTransaction transactions,
    ResolveNamedDeploymentTarget resolveTargetName,
    FindComputeProfileId findComputeId,
    FindStorageProfileId findStorageId,
    IMongoCollection<SeaweedFSService> resources,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    SelectPlacementCompute selectCompute,
    SelectPlacementStorage selectStorage
)
{
    public async Task<PrepareDeclarationReferencesOutcome> PrepareReferencesAsync(
        GitOperationInput operation,
        CancellationToken ct)
    {
        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(operation.Declaration.Spec);
        var targetAddress = new ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget);
        var computeAddress = new ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile);
        var storageAddress = new ResourceAddress("StorageProfile", spec.Storage.Profile);
        var pinned = await transactions.InvokeOutcomeAsync<SeaweedFSPlanningReferences>(
            async (tx, token) =>
            {
                var target = await git.ResolveAcceptedAsync(
                    new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, targetAddress),
                    tx.Session,
                    token);
                var compute = await git.ResolveAcceptedAsync(
                    new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, computeAddress),
                    tx.Session,
                    token);
                var storage = await git.ResolveAcceptedAsync(
                    new ResolveAcceptedGitReferenceRequest(operation.Context, operation.ResourceId, storageAddress),
                    tx.Session,
                    token);
                var placement = target is null || compute is null || storage is null
                    ? await LoadCurrentPlacementAsync(
                        operation.Context.TenantId,
                        operation.Declaration.Address.Name,
                        tx.Session,
                        token)
                    : null;
                return tx.Commit(new SeaweedFSPlanningReferences(target, compute, storage, placement));
            },
            ct);

        var targetId = pinned.TargetId;
        if (targetId is null)
        {
            var found = await resolveTargetName(
                new NamedDeploymentTargetRequest(
                    operation.Context.TenantId,
                    ResourceType,
                    targetAddress.Name,
                    pinned.Placement is { Runs: true }),
                ct);
            if (found is not DeploymentTargetLookupDto target)
                return Blocked(SeaweedFSDeclarationError.DeploymentTargetUnavailable);

            var result = await git.PinReferenceAsync(
                new PinGitReferenceRequest(
                    operation.Context,
                    operation.ResourceId,
                    new GitReferenceTarget(targetAddress, target.Id)),
                ct);
            if (result is StaleGitExecution stale)
                return stale;

            targetId = ((GitReferencePinned)result.Value).ResourceId;
        }

        // An accepted name keeps its ID for good, so only a profile that the placement may use is accepted.
        if (pinned.ComputeId is null)
        {
            if (await findComputeId(computeAddress.Name, ct) is not { } computeId || await selectCompute(
                    new PlacementProfileSelection(
                        operation.Context.TenantId,
                        ResourceType,
                        computeId,
                        targetId,
                        pinned.Placement),
                    ct) is PlacementProfileUnavailable)
                return Blocked(SeaweedFSDeclarationError.ComputeProfileUnavailable);

            var result = await git.PinReferenceAsync(
                new PinGitReferenceRequest(
                    operation.Context,
                    operation.ResourceId,
                    new GitReferenceTarget(computeAddress, computeId)),
                ct);
            if (result is StaleGitExecution stale)
                return stale;
        }

        if (pinned.StorageId is null)
        {
            if (await findStorageId(storageAddress.Name, ct) is not { } storageId || await selectStorage(
                    new PlacementProfileSelection(
                        operation.Context.TenantId,
                        ResourceType,
                        storageId,
                        targetId,
                        pinned.Placement),
                    spec.Storage.SizeGb,
                    ct) is PlacementProfileUnavailable)
                return Blocked(SeaweedFSDeclarationError.StorageProfileUnavailable);

            var result = await git.PinReferenceAsync(
                new PinGitReferenceRequest(
                    operation.Context,
                    operation.ResourceId,
                    new GitReferenceTarget(storageAddress, storageId)),
                ct);
            if (result is StaleGitExecution stale)
                return stale;
        }

        return new DeclarationReferencesPrepared();
    }

    public async Task<ReadPreviewReferencesOutcome> ReadPreviewReferencesAsync(
        ReadPreviewReferencesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(request.Consumer.Spec);
        var targetAddress = new ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget);
        var computeAddress = new ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile);
        var storageAddress = new ResourceAddress("StorageProfile", spec.Storage.Profile);
        var current = await LoadCurrentPlacementAsync(request.TenantId, request.Consumer.Address.Name, session, ct);
        var target = await resolveTargetName(
            new NamedDeploymentTargetRequest(
                request.TenantId,
                ResourceType,
                targetAddress.Name,
                current is { Runs: true }),
            ct);
        if (target is not DeploymentTargetLookupDto foundTarget ||
            !Matches(request.References, targetAddress, foundTarget.Id))
            return Blocked(SeaweedFSDeclarationError.DeploymentTargetUnavailable);
        if (await findComputeId(computeAddress.Name, ct) is not { } computeId ||
            !Matches(request.References, computeAddress, computeId) || await selectCompute(
                new PlacementProfileSelection(request.TenantId, ResourceType, computeId, foundTarget.Id, current),
                ct) is PlacementProfileUnavailable)
            return Blocked(SeaweedFSDeclarationError.ComputeProfileUnavailable);
        if (await findStorageId(storageAddress.Name, ct) is not { } storageId ||
            !Matches(request.References, storageAddress, storageId) || await selectStorage(
                new PlacementProfileSelection(request.TenantId, ResourceType, storageId, foundTarget.Id, current),
                spec.Storage.SizeGb,
                ct) is PlacementProfileUnavailable)
            return Blocked(SeaweedFSDeclarationError.StorageProfileUnavailable);

        return new GitPreviewReferencesSnapshot(
        [
            .. request.References.Where(item => item.Address != targetAddress && item.Address != computeAddress &&
                item.Address != storageAddress),
            new GitPreviewResolvedReference(
                targetAddress,
                foundTarget.Id,
                new DeclarationVersionToken(
                [
                    new DeclarationDocumentVersion(
                        DeploymentTargetVersionKeys.Revision(foundTarget.Id),
                        foundTarget.Revision),
                    new DeclarationDocumentVersion(
                        DeploymentTargetVersionKeys.WorkloadConfiguration(foundTarget.Id),
                        foundTarget.WorkloadConfiguration.Revision),
                ])),
            // A profile keeps its values for life, so an approved plan has no profile version to compare.
            new GitPreviewResolvedReference(computeAddress, computeId, new DeclarationVersionToken([])),
            new GitPreviewResolvedReference(storageAddress, storageId, new DeclarationVersionToken([])),
        ]);
    }

    internal async Task<ResourceDeploymentPlanningItem?> LoadCurrentPlacementAsync(
        string tenantId,
        string name,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await resources.Find(session, SeaweedFSFilters.ByName(tenantId, name)).FirstOrDefaultAsync(ct);
        return current is not null && await loadPlacements(
            new ResourceDeploymentPlanningRequest(tenantId, ResourceType, current.Id),
            session,
            ct) is ResourceDeploymentPlanningSnapshot { Items: [var placement] }
            ? placement
            : null;
    }

    private static bool Matches(
        IReadOnlyList<GitPreviewResolvedReference> references,
        ResourceAddress address,
        string id) => references.All(item => item.Address != address || item.ResourceId == id);

    private sealed record SeaweedFSPlanningReferences(
        string? TargetId,
        string? ComputeId,
        string? StorageId,
        ResourceDeploymentPlanningItem? Placement
    );
}
