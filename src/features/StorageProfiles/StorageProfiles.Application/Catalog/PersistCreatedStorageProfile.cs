// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.StorageProfiles.Application.Auditing;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Defaults;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Events;

namespace Pole.Features.StorageProfiles.Application.Catalog;

public union PersistCreatedStorageProfileOutcome(
    StorageProfile,
    StorageProfileTechnicalNameConflict,
    StorageProfileRevisionConflict,
    DeploymentTargetReferenceChangeRejected);

/// <summary>Creates a profile and records it, and any demoted default, for the actor.</summary>
public delegate Task<PersistCreatedStorageProfileOutcome> PersistCreatedStorageProfile(
    StorageProfile profile,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistCreatedStorageProfile(
    IMongoCollection<StorageProfile> storageProfiles,
    ApplyDeploymentTargetReferenceChanges applyTargetReferenceChanges,
    RunMongoOutcomeTransaction<PersistCreatedStorageProfileOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public Task<PersistCreatedStorageProfileOutcome> InvokeAsync(
        StorageProfile profile,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(actor);
        return runMongoTransaction(
            async (transaction, ct) =>
            {
                var references = await StorageProfileTargetReferences.ChangeAsync(
                    applyTargetReferenceChanges,
                    profile.Id,
                    [],
                    profile.TargetMappings,
                    transaction.Session,
                    ct);
                if (references is DeploymentTargetReferenceChangeRejected rejected)
                    return transaction.Abort(rejected);

                var demotedProfiles = new List<(StorageProfile Before, StorageProfile After)>();
                if (profile.IsDefault)
                {
                    var demoted = await StorageProfileDefaultPersistence.DemoteOtherDefaultsAsync(
                        storageProfiles,
                        transaction.Session,
                        exceptProfileId: null,
                        profile.UpdatedAtUtc,
                        ct);
                    if (demoted is StorageProfileRevisionConflict conflict)
                        return transaction.Abort(conflict);
                    if (demoted is StorageProfileDefaultsDemoted done)
                        demotedProfiles.AddRange(done.Profiles);
                }

                try
                {
                    await storageProfiles.InsertOneAsync(transaction.Session, profile, cancellationToken: ct);
                }
                catch (MongoWriteException duplicate) when (MongoDuplicateKey.IsForIndex(
                                                                duplicate,
                                                                StorageProfileTechnicalNames.UniqueIndexName))
                {
                    return transaction.Abort(new StorageProfileTechnicalNameConflict(profile.TechnicalName));
                }

                await appendAuditRecord(StorageProfileAudit.CreatedRecord(profile, actor), transaction.Session, ct);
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
                                profile.Id,
                                profile.Revision,
                                profile.TechnicalName,
                                EventCore.Create())),
                    ],
                    ct);
                return transaction.Commit(profile);
            },
            cancellationToken);
    }
}
