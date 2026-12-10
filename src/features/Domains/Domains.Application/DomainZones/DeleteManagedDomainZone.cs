// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Application.Common;
using Pole.Features.Domains.Application.Mongo;
using Pole.Features.Domains.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.Domains.Application.DomainZones;

public sealed record ManagedDomainZoneDeleted(
    string ZoneId
);

public sealed record GeneratedDomainZoneDeletionRejected(
    string ZoneId
);

public sealed record DomainZoneHasHostnameBindings(
    string ZoneId,
    long BindingCount
);

public sealed record DomainZoneDeletionConflict(
    string ZoneId
);

public sealed record DomainZoneGitOwned(
    string ZoneId
);

public sealed record ManagedDomainZoneReferenceRemovalRejected(
    string ZoneId,
    string DeploymentTargetId
);

public union DeleteManagedDomainZoneOutcome(
    ManagedDomainZoneDeleted,
    DomainZoneNotFound,
    GeneratedDomainZoneDeletionRejected,
    DomainZoneHasHostnameBindings,
    DomainZoneDeletionConflict,
    DomainZoneGitOwned,
    ManagedDomainZoneReferenceRemovalRejected);

public sealed record RemoveManagedDomainZoneRequest(
    string TenantId,
    string ZoneId,
    AuditActor Actor,
    GitLifecycleAuthority? Lifecycle = null
);

public delegate Task<DeleteManagedDomainZoneOutcome> DeleteManagedDomainZone(
    string tenantId,
    string zoneId,
    AuditActor actor,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

internal sealed class MongoDeleteManagedDomainZone(
    IMongoCollection<TenantDomainZone> zones,
    IMongoCollection<HostnameBinding> bindings,
    ApplyDeploymentTargetReferenceChanges applyDeploymentTargetReferenceChanges,
    StoreOutboxWrites outbox,
    IGitOpsMutations git,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<DeleteManagedDomainZoneOutcome> InvokeAsync(
        string tenantId,
        string zoneId,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default) => ExecuteAsync(
        new RemoveManagedDomainZoneRequest(tenantId, zoneId, actor),
        session,
        cancellationToken);

    internal async Task<DeleteManagedDomainZoneOutcome> ExecuteAsync(
        RemoveManagedDomainZoneRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        DomainTransactions.EnsureActive(session);
        var zone = await zones.Find(session, DomainFilters.ZoneById(request.TenantId, request.ZoneId))
            .FirstOrDefaultAsync(cancellationToken);
        if (zone is null)
            return new DomainZoneNotFound(request.ZoneId);

        if (zone.Kind == TenantDomainZoneKind.Generated)
            return new GeneratedDomainZoneDeletionRejected(request.ZoneId);

        if (!await git.AuthorizeAsync(
                new AuthorizeGitResourceMutationRequest(
                    request.TenantId,
                    "DomainZone",
                    request.ZoneId,
                    Lifecycle: request.Lifecycle,
                    LifecycleEffect: GitLifecycleMutationEffect.Remove),
                session,
                cancellationToken))
            return new DomainZoneGitOwned(request.ZoneId);

        var bindingCount = await bindings.CountDocumentsAsync(
            session,
            DomainFilters.BindingsForTenantZone(request.TenantId, request.ZoneId),
            cancellationToken: cancellationToken);
        if (bindingCount > 0)
            return new DomainZoneHasHostnameBindings(request.ZoneId, bindingCount);

        var deleted = await zones.DeleteOneAsync(
            session,
            DomainFilters.ZoneAtRevision(request.TenantId, zone),
            cancellationToken: cancellationToken);
        if (deleted.DeletedCount != 1)
            return new DomainZoneDeletionConflict(request.ZoneId);

        var unregistered = await applyDeploymentTargetReferenceChanges(
            new ApplyDeploymentTargetReferenceChangesRequest(
                Owner: new DeploymentTargetReferenceOwner(DeploymentTargetReferenceOwnerTypes.DomainZone, zone.Id),
                AddedDeploymentTargetIds: [],
                RemovedDeploymentTargetIds: [zone.DeploymentTargetId]),
            session: session,
            cancellationToken: cancellationToken);
        if (unregistered is not DeploymentTargetReferencesChanged)
            return new ManagedDomainZoneReferenceRemovalRejected(zone.Id, zone.DeploymentTargetId);
        await outbox(
            session,
            [OutboxWrite.Create((zone with { Revision = checked(zone.Revision + 1) }).ToChangedEvent())],
            cancellationToken);
        await appendAuditRecord(DomainZoneAudit.DeletedRecord(zone, request.Actor), session, cancellationToken);
        return new ManagedDomainZoneDeleted(zone.Id);
    }
}
