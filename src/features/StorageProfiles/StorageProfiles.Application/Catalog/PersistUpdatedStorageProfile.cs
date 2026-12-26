// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Application.Auditing;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Defaults;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Events;

namespace Pole.Features.StorageProfiles.Application.Catalog;

public union PersistUpdatedStorageProfileOutcome(
    StorageProfile,
    StorageProfileRevisionConflict,
    StorageProfileTargetsReferenced,
    DeploymentTargetReferenceChangeRejected);

/// <summary>
///     Replaces a profile and records the change, and any demoted default, for the actor. A target mapping is removed
///     only when no placement uses the profile on that target.
/// </summary>
public delegate Task<PersistUpdatedStorageProfileOutcome> PersistUpdatedStorageProfile(
    StorageProfile current,
    StorageProfile replacement,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistUpdatedStorageProfile(
    IMongoCollection<StorageProfile> storageProfiles,
    ApplyDeploymentTargetReferenceChanges applyTargetReferenceChanges,
    EnsureStorageProfileTargetsUnreferenced ensureTargetsUnreferenced,
    RunMongoOutcomeTransaction<PersistUpdatedStorageProfileOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public Task<PersistUpdatedStorageProfileOutcome> InvokeAsync(
        StorageProfile current,
        StorageProfile replacement,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        EnsureSameFixedValues(current, replacement);
        ArgumentNullException.ThrowIfNull(actor);
        var removedTargetIds = current.TargetMappings
            .Select(mapping => mapping.DeploymentTargetId)
            .Except(replacement.TargetMappings.Select(mapping => mapping.DeploymentTargetId), StringComparer.Ordinal)
            .ToArray();
        return runMongoTransaction(
            async (transaction, ct) =>
            {
                if (current == replacement)
                {
                    var exists = await storageProfiles.Find(
                            transaction.Session,
                            StorageProfileFilters.AtSnapshot(current))
                        .AnyAsync(ct);
                    return exists
                        ? transaction.Commit(current)
                        : transaction.Abort(new StorageProfileRevisionConflict(current.Id));
                }

                if (replacement.Revision != checked(current.Revision + 1))
                    throw new ArgumentException("A changed profile must advance its revision exactly once.");

                if (removedTargetIds.Length > 0 && await ensureTargetsUnreferenced(
                        new EnsureStorageProfileTargetsUnreferencedRequest(current.Id, removedTargetIds),
                        transaction.Session,
                        ct) is StorageProfileTargetsReferenced referenced)
                    return transaction.Abort(referenced);

                var references = await StorageProfileTargetReferences.ChangeAsync(
                    applyTargetReferenceChanges,
                    current.Id,
                    current.TargetMappings,
                    replacement.TargetMappings,
                    transaction.Session,
                    ct);
                if (references is DeploymentTargetReferenceChangeRejected rejected)
                    return transaction.Abort(rejected);

                var demotedProfiles = new List<(StorageProfile Before, StorageProfile After)>();
                if (replacement.IsDefault)
                {
                    var demoted = await StorageProfileDefaultPersistence.DemoteOtherDefaultsAsync(
                        storageProfiles,
                        transaction.Session,
                        replacement.Id,
                        replacement.UpdatedAtUtc,
                        ct);
                    if (demoted is StorageProfileRevisionConflict conflict)
                        return transaction.Abort(conflict);
                    if (demoted is StorageProfileDefaultsDemoted done)
                        demotedProfiles.AddRange(done.Profiles);
                }

                var replacementWrite = await storageProfiles.ReplaceOneAsync(
                    transaction.Session,
                    StorageProfileFilters.AtSnapshot(current),
                    replacement,
                    cancellationToken: ct);
                if (replacementWrite.ModifiedCount != 1)
                    return transaction.Abort(new StorageProfileRevisionConflict(current.Id));
                if (StorageProfileAudit.UpdatedRecord(current, replacement, actor) is { } record)
                    await appendAuditRecord(record, transaction.Session, ct);
                await StorageProfileAudit.AppendDemotionsAsync(
                    appendAuditRecord,
                    demotedProfiles,
                    actor,
                    transaction.Session,
                    ct);
                await storeOutboxWrites(
                    transaction.Session,
                    [
                        OutboxWrite.Create(
                            new StorageProfileCatalogChangedEvent(
                                replacement.Id,
                                replacement.Revision,
                                replacement.TechnicalName,
                                EventCore.Create())),
                    ],
                    ct);
                return transaction.Commit(replacement);
            },
            cancellationToken);
    }

    private static void EnsureSameFixedValues(StorageProfile current, StorageProfile replacement)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        if (!current.HasSameFixedValues(replacement))
            throw new ArgumentException(
                "A storage-profile replacement must preserve the values fixed at creation.",
                nameof(replacement));
    }
}
