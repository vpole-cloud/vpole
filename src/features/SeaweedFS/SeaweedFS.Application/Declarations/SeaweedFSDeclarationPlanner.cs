// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.StorageProfiles.Contracts;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSDeclarations;
using static Pole.Features.SeaweedFS.Application.Declarations.SeaweedFSPlanning;

namespace Pole.Features.SeaweedFS.Application.Declarations;

internal sealed class SeaweedFSDeclarationPlanner(
    IMongoCollection<SeaweedFSService> resources,
    IGitOpsMutations git,
    LoadIsolationScopePlanningSnapshot loadScope,
    FenceIsolationScopePlanningSnapshot fenceScope,
    ResolveDeploymentTargetPlanningSnapshot loadTarget,
    FenceDeploymentTargetPlanningSnapshot fenceTarget,
    ResolveComputeProfilePlanningSnapshot loadCompute,
    FenceComputeProfilePlanningSnapshot fenceCompute,
    ResolveStorageProfilePlanningSnapshot loadStorage,
    FenceStorageProfilePlanningSnapshot fenceStorage,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    FenceResourceDeploymentPlanningSnapshot fencePlacements
)
{
    public async Task<ReadCurrentDeclarationOutcome> ReadCurrentAsync(
        ReadCurrentDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = request.Operation is { } operation
            ? await resources.Find(session, SeaweedFSFilters.ById(request.TenantId, operation.ResourceId))
                .FirstOrDefaultAsync(ct)
            : null;
        current ??= await resources.Find(session, SeaweedFSFilters.ByName(request.TenantId, request.Address.Name))
            .FirstOrDefaultAsync(ct);
        if (current is null || current.Lifecycle is DeletedSeaweedFSLifecycle)
            return new CurrentDeclarationMissing();

        if (current.Name != request.Address.Name)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        if (current.Lifecycle is DeletingSeaweedFSLifecycle or PurgingSeaweedFSLifecycle)
            return Blocked(SeaweedFSDeclarationError.ResourceDeleting);

        var placement = await LoadPlacementAsync(current, session, ct);
        if (placement is null)
            return Blocked(SeaweedFSDeclarationError.PlacementUnavailable);

        var item = placement.Items[0];
        var phase = request.Operation?.Phase ?? DeclarationPhase.Configure;
        return new CurrentDeclaration(
            current.Id,
            new DeclarationVersionToken(
            [
                new DeclarationDocumentVersion(DeclarationVersionKeys.Resource(Kind, current.Id), current.Revision),
                new DeclarationDocumentVersion(
                    DeclarationVersionKeys.PlanningFence(Kind, current.Id),
                    current.PlanningFence),
                new DeclarationDocumentVersion(ResourceDeploymentVersionKeys.Revision(item.DeploymentId), item.Revision),
            ]),
            Project(
                phase,
                Identity(
                    current.ResourceGroupId,
                    item.IsolationScopeId,
                    item.DeploymentTargetId,
                    current.Spec.Mode,
                    current.Spec.Storage.SizeGb,
                    item.Storage!,
                    MetadataPostgresId(current),
                    item.Compute),
                current.Tags),
            phase == DeclarationPhase.Prepare || current.IsActive
                ? DeclarationConfigurationState.Configured
                : DeclarationConfigurationState.Prepared);
    }

    public async Task<ProjectDesiredDeclarationOutcome> ProjectDesiredAsync(
        ProjectDesiredDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (request.Operation is null)
            return Blocked(SeaweedFSDeclarationError.AcceptedSnapshotRequired);

        var loaded = await ReadPlanningAsync(request.Operation, session, ct);
        if (loaded is DeclarationReadBlocked blocked)
            return blocked;

        var dependencies = (SeaweedFSPlanningDependencies)loaded.Value;
        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(request.Declaration.Spec);
        return Project(
                request.Operation.Phase,
                DesiredIdentity(spec, dependencies),
                spec.Tags) with
            {
                Dependencies = new DeclarationVersionToken(DependencyVersions(dependencies)),
            };
    }

    public async Task<FenceDeclarationOutcome> FenceAsync(
        FenceDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var loaded = await ReadPlanningAsync(request.Operation, session, ct);
        if (loaded is DeclarationReadBlocked blocked)
            return blocked;

        var dependencies = (SeaweedFSPlanningDependencies)loaded.Value;
        if (!DependencyVersions(dependencies).All(request.Expected.Documents.Contains))
            return new DeclarationPreconditionsChanged();

        var expectedRoot = request.Expected.Documents.SingleOrDefault(item =>
            item.DocumentId == DeclarationVersionKeys.Resource(Kind, request.Operation.ResourceId));
        if (dependencies.Current is { } current)
        {
            if (expectedRoot?.Revision != current.Revision || !request.Expected.Documents.Contains(
                    new DeclarationDocumentVersion(
                        DeclarationVersionKeys.PlanningFence(Kind, current.Id),
                        current.PlanningFence)))
                return new DeclarationPreconditionsChanged();

            var fenced = await resources.UpdateOneAsync(
                session,
                SeaweedFSFilters.AtRevision(current),
                Builders<SeaweedFSService>.Update.Inc(value => value.PlanningFence, 1),
                cancellationToken: ct);
            if (fenced.ModifiedCount != 1)
                return new DeclarationPreconditionsChanged();
        }
        else if (expectedRoot is not null)
        {
            return new DeclarationPreconditionsChanged();
        }

        if (await fenceScope(dependencies.Scope, session, ct) is not IsolationScopePlanningFenced ||
            await fenceTarget(dependencies.Target, session, ct) is not DeploymentTargetPlanningFenced ||
            await fenceCompute(dependencies.Compute, session, ct) is not ComputeProfilePlanningFenced ||
            await fenceStorage(dependencies.Storage, session, ct) is not StorageProfilePlanningFenced)
            return new DeclarationPreconditionsChanged();

        if (dependencies.Placements is { } placements &&
            await fencePlacements(placements, session, ct) is not ResourceDeploymentPlanningFenced)
            return new DeclarationPreconditionsChanged();

        return new DeclarationFenced();
    }

    /// <summary>Resolves every accepted reference and catalog policy the declaration depends on.</summary>
    internal async Task<ReadSeaweedFSPlanningOutcome> ReadPlanningAsync(
        GitOperationInput operation,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var spec = DeclarationJson.Read<SeaweedFSDeclaration>(operation.Declaration.Spec);
        var context = operation.Context;

        Task<string?> Accepted(ResourceAddress address) => git.ResolveAcceptedAsync(
            new ResolveAcceptedGitReferenceRequest(context, operation.ResourceId, address),
            session,
            ct);

        var groupId = await Accepted(new ResourceAddress("ResourceGroup", spec.ResourceGroup));
        if (groupId is null)
            return Blocked(SeaweedFSDeclarationError.ResourceGroupUnavailable);

        var scopeId = spec.Placement.IsolationScope is { } scopeName
            ? await Accepted(new ResourceAddress("IsolationScope", scopeName))
            : null;
        if (spec.Placement.IsolationScope is not null && scopeId is null)
            return Blocked(SeaweedFSDeclarationError.IsolationScopeUnavailable);
        if (await loadScope(new IsolationScopePlanningRequest(context.TenantId, groupId, scopeId), session, ct) is not
            IsolationScopePlanningSnapshot scope)
            return Blocked(SeaweedFSDeclarationError.IsolationScopeUnavailable);

        var targetId = await Accepted(new ResourceAddress("DeploymentTarget", spec.Placement.DeploymentTarget));
        if (targetId is null || await loadTarget(
                new DeploymentTargetAdmissionRequest(
                    context.TenantId,
                    ResourceType,
                    scope.IsolationScopeId,
                    targetId,
                    DeploymentTargetRequiredCapabilities.None),
                session,
                ct) is not DeploymentTargetPlanningSnapshot target)
            return Blocked(SeaweedFSDeclarationError.DeploymentTargetUnavailable);

        var computeId = await Accepted(new ResourceAddress("ComputeProfile", spec.Placement.ComputeProfile.Name));
        if (computeId is null || await loadCompute(
                new ComputeProfilePlanningRequest(
                    context.TenantId,
                    ResourceType,
                    computeId,
                    targetId,
                    spec.Placement.ComputeProfile.Revision),
                session,
                ct) is not ComputeProfilePlanningSnapshot compute)
            return Blocked(SeaweedFSDeclarationError.ComputeProfileUnavailable);
        if (!string.IsNullOrWhiteSpace(compute.Compute.RuntimeClassName))
            return Blocked(SeaweedFSDeclarationError.RuntimeClassUnsupported);

        var storageId = await Accepted(new ResourceAddress("StorageProfile", spec.Storage.Profile.Name));
        if (storageId is null || await loadStorage(
                new StorageProfilePlanningRequest(
                    context.TenantId,
                    ResourceType,
                    storageId,
                    targetId,
                    spec.Storage.SizeGb,
                    spec.Storage.Profile.Revision),
                session,
                ct) is not StorageProfilePlanningSnapshot storage)
            return Blocked(SeaweedFSDeclarationError.StorageProfileUnavailable);

        string? metadataPostgresId = null;
        if (spec.Metadata is { } metadata)
        {
            metadataPostgresId = await Accepted(PostgresAddress(metadata));
            if (metadataPostgresId is null)
                return Blocked(SeaweedFSDeclarationError.MetadataPostgresUnavailable);
        }

        var current = await resources.Find(session, SeaweedFSFilters.ById(context.TenantId, operation.ResourceId))
            .FirstOrDefaultAsync(ct);
        if (current?.Lifecycle is DeletingSeaweedFSLifecycle or PurgingSeaweedFSLifecycle or DeletedSeaweedFSLifecycle)
            return Blocked(SeaweedFSDeclarationError.ResourceDeleting);

        ResourceDeploymentPlanningSnapshot? placements = null;
        if (current is not null)
        {
            placements = await LoadPlacementAsync(current, session, ct);
            if (placements is null)
                return Blocked(SeaweedFSDeclarationError.PlacementUnavailable);
        }
        else if (operation.Phase != DeclarationPhase.Prepare)
        {
            return Blocked(SeaweedFSDeclarationError.PlacementUnavailable);
        }

        return new SeaweedFSPlanningDependencies(current, scope, target, compute, storage, metadataPostgresId, placements);
    }

    internal static SeaweedFSManagedIdentity DesiredIdentity(
        SeaweedFSDeclaration spec,
        SeaweedFSPlanningDependencies dependencies) => Identity(
        dependencies.Scope.ResourceGroupId,
        dependencies.Scope.IsolationScopeId,
        dependencies.Target.Target.Id,
        spec.DomainMode,
        spec.Storage.SizeGb,
        StorageConfiguration(dependencies.Storage.Storage),
        dependencies.MetadataPostgresId,
        dependencies.Compute.Compute.ToResourceDeploymentConfiguration());

    private async Task<ResourceDeploymentPlanningSnapshot?> LoadPlacementAsync(
        SeaweedFSService current,
        IClientSessionHandle session,
        CancellationToken ct) => await loadPlacements(
            new ResourceDeploymentPlanningRequest(current.TenantId, ResourceType, current.Id),
            session,
            ct) is ResourceDeploymentPlanningSnapshot { Items.Count: 1 } found &&
        found.Items[0].State != ResourceDeploymentPlanningState.Deleting &&
        found.Items[0].ResourceGroupId == current.ResourceGroupId && found.Items[0].Storage is not null
            ? found
            : null;
}
