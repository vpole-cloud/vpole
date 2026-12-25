// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;

namespace Pole.Features.SeaweedFS.Application.Services;

public union SeaweedFSInstanceLoad(
    SeaweedFSService,
    SeaweedFSNotFound,
    SeaweedFSConflict);

/// <summary>The exact deployment revision and compute an apply is fenced on.</summary>
public sealed record SeaweedFSApplyTarget(
    string DeploymentId,
    long DeploymentRevision,
    ComputeProfileReference Compute
)
{
    public static SeaweedFSApplyTarget Of(ResourceDeploymentPlanningItem placement) => new(
        placement.DeploymentId,
        placement.Revision,
        new ComputeProfileReference(placement.Compute.ComputeProfileId));

    public static SeaweedFSApplyTarget Of(PlacementSummaryDto placement) => new(
        placement.DeploymentId,
        placement.DeploymentRevision,
        placement.Compute.Profile);
}

public union SeaweedFSInstanceCommit(
    PlacementSummaryDto,
    SeaweedFSConflict);

/// <summary>
/// Transaction stages shared by every user mutation: load and fence the instance, persist its next revision,
/// request the exact deployment apply and record the change event atomically.
/// </summary>
public sealed class SeaweedFSInstanceChanges(
    IMongoCollection<SeaweedFSService> services,
    LoadResourceDeployment loadDeployment,
    RequestExactResourceDeploymentApply apply,
    FenceRegisteredResource fence,
    StoreOutboxWrites outbox
)
{
    public Task<PlacementSummaryDto?> LoadPlacementAsync(
        string tenant,
        string id,
        CancellationToken ct) => loadDeployment(new(tenant, SeaweedFSResourceDeployment.ResourceType, id), ct);

    public async Task<SeaweedFSInstanceLoad> LoadAsync(
        IClientSessionHandle session,
        string tenant,
        string id,
        PlacementSummaryDto? placement,
        CancellationToken ct)
    {
        var service = await services.Find(session, SeaweedFSFilters.ById(tenant, id)).FirstOrDefaultAsync(ct);
        if (service is null)
            return new SeaweedFSNotFound();
        if (placement is null)
            return SeaweedFSConflict.PlacementUnavailable;
        return service;
    }

    public async Task<SeaweedFSConflict?> FenceAsync(
        IClientSessionHandle session,
        SeaweedFSService service,
        CancellationToken ct) =>
        await fence(new(service.TenantId, SeaweedFSResourceDeployment.ResourceType, service.Id), session, ct) is null
            ? SeaweedFSConflict.RegistrationUnavailable
            : null;

    public Task<SeaweedFSInstanceCommit> CommitAsync(
        IClientSessionHandle session,
        SeaweedFSService current,
        SeaweedFSService replacement,
        PlacementSummaryDto placement,
        string operation,
        string? bucketId,
        CancellationToken ct) => CommitAsync(
        session,
        current,
        replacement,
        SeaweedFSApplyTarget.Of(placement),
        operation,
        bucketId,
        ct);

    public async Task<SeaweedFSInstanceCommit> CommitAsync(
        IClientSessionHandle session,
        SeaweedFSService current,
        SeaweedFSService replacement,
        SeaweedFSApplyTarget target,
        string operation,
        string? bucketId,
        CancellationToken ct)
    {
        var replaced = await services.ReplaceAtRevisionAsync(session, current, replacement, ct);
        if (replaced.ModifiedCount != 1)
            return SeaweedFSConflict.Revision;

        var applied = await apply(
            new(
                replacement.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                replacement.Id,
                target.DeploymentId,
                target.DeploymentRevision,
                target.Compute,
                ResourceRevision: replacement.Revision),
            session,
            ct);
        if (applied is ResourceDeploymentMutationError error)
            return error.Value is ResourceDeploymentChanged
                ? SeaweedFSConflict.DeploymentChanged
                : SeaweedFSConflict.PlacementUnavailable;

        await outbox(session, [Changed(replacement, operation, bucketId)], ct);
        return (PlacementSummaryDto)applied.Value;
    }

    /// <summary>
    /// Persists a change of an instance whose deferred placement never ran: there is nothing to apply, and applying
    /// would activate it.
    /// </summary>
    public async Task<SeaweedFSConflict?> CommitWithoutApplyAsync(
        IClientSessionHandle session,
        SeaweedFSService current,
        SeaweedFSService replacement,
        string operation,
        CancellationToken ct)
    {
        var replaced = await services.ReplaceAtRevisionAsync(session, current, replacement, ct);
        if (replaced.ModifiedCount != 1)
            return SeaweedFSConflict.Revision;
        await outbox(session, [Changed(replacement, operation, null)], ct);
        return null;
    }

    public static OutboxWrite Changed(
        SeaweedFSService service,
        string operation,
        string? bucketId) => OutboxWrite.Create(
        new SeaweedFSServiceChangedEvent(
            service.Id,
            service.Name,
            service.ResourceGroupId,
            service.Revision,
            operation,
            EventCore.Create(service.TenantId),
            bucketId));
}
