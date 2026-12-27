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

namespace Pole.Features.ComputeProfiles.Application.Catalog;

public union PersistCreatedComputeProfileOutcome(
    ComputeProfile,
    ComputeProfileRevisionConflict,
    ComputeProfileTechnicalNameConflict,
    DeploymentTargetReferenceChangeRejected);

/// <summary>Creates a profile and records it, and any demoted default, for the actor.</summary>
public delegate Task<PersistCreatedComputeProfileOutcome> PersistCreatedComputeProfile(
    ComputeProfile profile,
    AuditActor actor,
    CancellationToken cancellationToken = default);

/// <summary>
///     Creates the built-in default profile. It never demotes another default: the unique index refuses the
///     profile when one exists, so a default that an administrator just created stays.
/// </summary>
public delegate Task<PersistCreatedComputeProfileOutcome> PersistBuiltInComputeProfile(
    ComputeProfile profile,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistCreatedComputeProfile(
    IMongoCollection<ComputeProfile> computeProfiles,
    ApplyDeploymentTargetReferenceChanges applyTargetReferenceChanges,
    RunMongoOutcomeTransaction<PersistCreatedComputeProfileOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public Task<PersistCreatedComputeProfileOutcome> InvokeAsync(
        ComputeProfile profile,
        AuditActor actor,
        CancellationToken cancellationToken = default) => PersistAsync(
        profile,
        actor,
        replacesDefault: true,
        cancellationToken);

    public Task<PersistCreatedComputeProfileOutcome> InvokeBuiltInAsync(
        ComputeProfile profile,
        CancellationToken cancellationToken = default) => PersistAsync(
        profile,
        ComputeProfileAudit.Bootstrap,
        replacesDefault: false,
        cancellationToken);

    private Task<PersistCreatedComputeProfileOutcome> PersistAsync(
        ComputeProfile profile,
        AuditActor actor,
        bool replacesDefault,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(actor);
        return runMongoTransaction(
            async (transaction, ct) =>
            {
                var references = await ComputeProfileTargetReferences.ApplyChangesAsync(
                    applyTargetReferenceChanges,
                    profile,
                    profile.TargetMappings.Select(mapping => mapping.DeploymentTargetId),
                    [],
                    transaction.Session,
                    ct);
                if (references is DeploymentTargetReferenceChangeRejected error)
                    return transaction.Abort(error);

                var demotedProfiles = new List<(ComputeProfile Before, ComputeProfile After)>();
                if (profile.IsDefault && replacesDefault)
                {
                    var demoted = await ComputeProfileDefaultPersistence.DemoteOtherDefaultsAsync(
                        computeProfiles,
                        transaction.Session,
                        exceptProfileId: null,
                        profile.UpdatedAtUtc,
                        ct);
                    if (demoted is ComputeProfileRevisionConflict conflict)
                        return transaction.Abort(conflict);
                    if (demoted is ComputeProfileDefaultsDemoted done)
                        demotedProfiles.AddRange(done.Profiles);
                }

                try
                {
                    await computeProfiles.InsertOneAsync(transaction.Session, profile, cancellationToken: ct);
                }
                catch (MongoWriteException duplicate) when (MongoDuplicateKey.IsForIndex(
                                                                duplicate,
                                                                ComputeProfileTechnicalNames.UniqueIndexName))
                {
                    return transaction.Abort(new ComputeProfileTechnicalNameConflict(profile.TechnicalName));
                }

                await appendAuditRecord(ComputeProfileAudit.CreatedRecord(profile, actor), transaction.Session, ct);
                await ComputeProfileAuditRecords.AppendDemotionsAsync(
                    appendAuditRecord,
                    demotedProfiles,
                    actor,
                    transaction.Session,
                    ct);
                await storeOutboxWrites(
                    transaction.Session,
                    [OutboxWrite.Create(new ComputeProfileCatalogChangedEvent(profile.Id, profile.Revision))],
                    ct);
                return transaction.Commit(profile);
            },
            cancellationToken);
    }
}
