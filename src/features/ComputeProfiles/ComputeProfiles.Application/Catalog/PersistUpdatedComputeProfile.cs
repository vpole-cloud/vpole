// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.ComputeProfiles.Application.Auditing;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Defaults;
using Pole.Features.ComputeProfiles.Application.Mongo;
using Pole.Features.ComputeProfiles.Application.Resolution;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.ComputeProfiles.Events;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ComputeProfiles.Application.Catalog;

public union PersistUpdatedComputeProfileOutcome(
    ComputeProfile,
    ComputeProfileRevisionConflict,
    DefaultComputeProfileCannotBeDemoted,
    ComputeProfileTargetsReferenced,
    DeploymentTargetReferenceChangeRejected);

/// <summary>
///     Replaces a profile and records the change, and any demoted default, for the actor. A target mapping is removed
///     only when no placement uses the profile on that target.
/// </summary>
public delegate Task<PersistUpdatedComputeProfileOutcome> PersistUpdatedComputeProfile(
    ComputeProfile current,
    ComputeProfile replacement,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistUpdatedComputeProfile(
    IMongoCollection<ComputeProfile> computeProfiles,
    ApplyDeploymentTargetReferenceChanges applyTargetReferenceChanges,
    EnsureComputeProfileTargetsUnreferenced ensureTargetsUnreferenced,
    RunMongoOutcomeTransaction<PersistUpdatedComputeProfileOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites,
    ComputeProfileHistory history,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public Task<PersistUpdatedComputeProfileOutcome> InvokeAsync(
        ComputeProfile current,
        ComputeProfile replacement,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ComputeProfilePersistenceGuards.EnsureSameFixedValues(current, replacement);
        if (current.IsDefault && !replacement.IsDefault)
            return Task.FromResult<PersistUpdatedComputeProfileOutcome>(
                new DefaultComputeProfileCannotBeDemoted(current.Id));

        var currentTargetIds = current.TargetMappings
            .Select(mapping => mapping.DeploymentTargetId)
            .ToHashSet(StringComparer.Ordinal);
        var replacementTargetIds = replacement.TargetMappings
            .Select(mapping => mapping.DeploymentTargetId)
            .ToHashSet(StringComparer.Ordinal);
        var removedTargetIds = currentTargetIds.Except(replacementTargetIds, StringComparer.Ordinal).ToArray();

        return runMongoTransaction(
            async (transaction, ct) =>
            {
                if (removedTargetIds.Length > 0 && await ensureTargetsUnreferenced(
                        new EnsureComputeProfileTargetsUnreferencedRequest(current.Id, removedTargetIds),
                        transaction.Session,
                        ct) is ComputeProfileTargetsReferenced referenced)
                    return transaction.Abort(referenced);

                var references = await ComputeProfileTargetReferences.ApplyChangesAsync(
                    applyTargetReferenceChanges,
                    replacement,
                    replacementTargetIds.Except(currentTargetIds, StringComparer.Ordinal),
                    removedTargetIds,
                    transaction.Session,
                    ct);
                if (references is DeploymentTargetReferenceChangeRejected error)
                    return transaction.Abort(error);

                var demotedProfiles = new List<(ComputeProfile Before, ComputeProfile After)>();
                if (replacement.IsDefault)
                {
                    var demoted = await ComputeProfileDefaultPersistence.DemoteOtherDefaultsAsync(
                        computeProfiles,
                        history,
                        transaction.Session,
                        replacement.Id,
                        replacement.UpdatedAtUtc,
                        ct);
                    if (demoted is ComputeProfileRevisionConflict conflict)
                        return transaction.Abort(conflict);
                    if (demoted is ComputeProfileDefaultsDemoted done)
                        demotedProfiles.AddRange(done.Profiles);
                }

                var replaced = await computeProfiles.ReplaceOneAsync(
                    transaction.Session,
                    ComputeProfileFilters.AtSnapshot(current),
                    replacement,
                    cancellationToken: ct);
                if (replaced.ModifiedCount != 1)
                    return transaction.Abort(new ComputeProfileRevisionConflict(current.Id));

                await history.StoreAsync(replacement, transaction.Session, ct);
                await history.StoreAsync(current, transaction.Session, ct);
                if (ComputeProfileAudit.UpdatedRecord(current, replacement, actor) is { } record)
                    await appendAuditRecord(record, transaction.Session, ct);
                await ComputeProfileAuditRecords.AppendDemotionsAsync(
                    appendAuditRecord,
                    demotedProfiles,
                    actor,
                    transaction.Session,
                    ct);
                await storeOutboxWrites(
                    transaction.Session,
                    [OutboxWrite.Create(new ComputeProfileCatalogChangedEvent(replacement.Id, replacement.Revision))],
                    ct);
                return transaction.Commit(replacement);
            },
            cancellationToken);
    }
}
