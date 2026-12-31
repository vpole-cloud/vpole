// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>
///     Ends the time in which a deleted instance can be restored, so the retention job erases it and all its buckets now.
///     Only a user sends the command. A repeated one changes nothing.
/// </summary>
[RequiresTenantPermission(SeaweedFSPermissions.Delete)]
public sealed record EraseSeaweedFS(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null
) : IMediatorRequest<SeaweedFSCommandOutcome>, ITenantResourceByNameOperation<SeaweedFSService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class EraseSeaweedFSHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<SeaweedFSService> services,
    LoadSeaweedFSByName loadInstance,
    ReloadSeaweedFS reloadInstance,
    LoadResourceDeployment loadPlacement,
    RecordResourceRetention recordRetention,
    StoreOutboxWrites storeOutboxWrites,
    IGitLifecycleCleanupProofRecorder cleanupProofs,
    SeaweedFSCommandTransaction transaction,
    TimeProvider clock
) : IMediatorOutcomeHandler<EraseSeaweedFS, SeaweedFSCommandOutcome>
{
    public async Task<SeaweedFSCommandOutcome> HandleAsync(EraseSeaweedFS command, CancellationToken cancellationToken)
    {
        var expectedId = authorizedNames.IdOf(command, actors.Current);
        var instance = await loadInstance(command.TenantId, command.Name, cancellationToken);
        if (instance is null || instance.Id != expectedId)
            return new SeaweedFSCommandError(new SeaweedFSNameNotFound(command.Name));
        if (command.ExpectedVersions?.Contains(new ResourceVersion(instance.Id, instance.Revision)) == false)
            return new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));

        return await transaction.RunAsync(
            instance,
            async (session, token) =>
            {
                if (await reloadInstance(instance, session, token) is not { } current)
                    return Changed();
                if (await loadPlacement(
                        new LoadResourceDeploymentRequest(
                            current.TenantId,
                            SeaweedFSResourceDeployment.ResourceType,
                            current.Id),
                        cancellationToken: token) is not { } placement)
                    return new SeaweedFSCommandError(
                        new ResourceDeploymentMutationError(new ResourceDeploymentPlacementUnavailable(current.Id)));

                var now = clock.GetUtcNow().UtcDateTime;
                if (current.Lifecycle.IsBeingErased(now))
                    return new PlacedSeaweedFS(current, placement, Changed: false);
                if (!current.Lifecycle.IsRestorable(now))
                    return new SeaweedFSCommandError(new SeaweedFSEraseUnavailable(current.Id));

                // Git may still own the instance that it removed. An erasure changes nothing that Git declares, and the
                // run that removed the instance waits for exactly this end.
                var erased = current.EraseNow(now);
                if ((await services.ReplaceAtRevisionAsync(session, current, erased, token)).ModifiedCount != 1)
                    return Changed();
                await cleanupProofs.RecordDeletionStepAsync(current, erased, session, token);
                await recordRetention(
                    new RecordResourceRetentionRequest(
                        erased.TenantId,
                        SeaweedFSResourceDeployment.ResourceType,
                        erased.Id,
                        ((DeletingSeaweedFSLifecycle)erased.Lifecycle).DeletionDeadlineUtc),
                    session,
                    token);
                await storeOutboxWrites(
                    session,
                    [SeaweedFSInstanceChanges.Changed(erased, SeaweedFSChangeOperations.ErasureRequested, null)],
                    token);
                return new PlacedSeaweedFS(
                    erased,
                    placement,
                    SeaweedFSAudit.Entry(erased, SeaweedFSAudit.ErasureRequested, []));
            },
            cancellationToken);

        SeaweedFSStepOutcome Changed() => command.ExpectedVersions is null
            ? new SeaweedFSCommandError(new SeaweedFSUpdateConflict(instance.Id))
            : new SeaweedFSCommandError(new SeaweedFSRevisionChanged(instance.Id));
    }
}
