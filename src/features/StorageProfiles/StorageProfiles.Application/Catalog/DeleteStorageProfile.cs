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
using Pole.Features.StorageProfiles.Application.Endpoints;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Events;

namespace Pole.Features.StorageProfiles.Application.Catalog;

public sealed record DefaultStorageProfileCannotBeDeleted(
    string StorageProfileId
);

public sealed record StorageProfileDeleted(
    string StorageProfileId
);

/// <summary>
///     Deletes a profile that no placement uses. A backup archive does not keep its profile: whoever restores it
///     chooses another one.
/// </summary>
public delegate Task<DeleteStorageProfileOutcome> DeleteStorageProfile(
    string storageProfileId,
    long expectedRevision,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoDeleteStorageProfile(
    IMongoCollection<StorageProfile> storageProfiles,
    ApplyDeploymentTargetReferenceChanges applyTargetReferenceChanges,
    EnsureStorageProfileUnreferenced ensureUnreferenced,
    RunMongoOutcomeTransaction<DeleteStorageProfileOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public Task<DeleteStorageProfileOutcome> InvokeAsync(
        string storageProfileId,
        long expectedRevision,
        AuditActor actor,
        CancellationToken cancellationToken = default) => runMongoTransaction(
        async (transaction, ct) =>
        {
            var profile = await storageProfiles.Find(transaction.Session, StorageProfileFilters.ById(storageProfileId))
                .FirstOrDefaultAsync(ct);
            if (profile is null)
                return transaction.Abort(new StorageProfileNotFound(storageProfileId));

            if (profile.Revision != expectedRevision)
                return transaction.Abort(new StorageProfileRevisionConflict(storageProfileId));

            if (profile.IsDefault)
                return transaction.Abort(new DefaultStorageProfileCannotBeDeleted(storageProfileId));

            if (await ensureUnreferenced(storageProfileId, transaction.Session, ct) is
                StorageProfileReferencedByResourceDeployment referenced)
                return transaction.Abort(referenced);

            var deleted = await storageProfiles.DeleteOneAsync(
                transaction.Session,
                StorageProfileFilters.AtSnapshot(profile),
                cancellationToken: ct);
            if (deleted.DeletedCount != 1)
                return transaction.Abort(new StorageProfileRevisionConflict(storageProfileId));

            var references = await StorageProfileTargetReferences.ChangeAsync(
                applyTargetReferenceChanges,
                profile.Id,
                profile.TargetMappings,
                [],
                transaction.Session,
                ct);
            if (references is DeploymentTargetReferenceChangeRejected rejected)
                return transaction.Abort(rejected);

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
            await appendAuditRecord(StorageProfileAudit.DeletedRecord(profile, actor), transaction.Session, ct);
            return transaction.Commit(new StorageProfileDeleted(storageProfileId));
        },
        cancellationToken);
}
