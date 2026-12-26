// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.DeploymentTargets.Application.Auditing;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Mongo;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.DeploymentTargets.Events;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.DeploymentTargets.Application.Catalog;

public union PersistCreatedDeploymentTargetOutcome(DeploymentTarget, ClusterAlreadyConnected);

/// <summary>Connects the only target, makes it the default and records it for the actor.</summary>
public delegate Task<PersistCreatedDeploymentTargetOutcome> PersistCreatedDeploymentTarget(
    DeploymentTarget deploymentTarget,
    AuditActor actor,
    CancellationToken cancellationToken = default);

internal sealed class MongoPersistCreatedDeploymentTarget(
    IMongoCollection<DeploymentTarget> deploymentTargets,
    IMongoCollection<DeploymentTargetSettings> settings,
    RunMongoOutcomeTransaction<PersistCreatedDeploymentTargetOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites,
    AppendPlatformAuditRecord appendAuditRecord
)
{
    public async Task<PersistCreatedDeploymentTargetOutcome> InvokeAsync(
        DeploymentTarget deploymentTarget,
        AuditActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deploymentTarget);
        ArgumentNullException.ThrowIfNull(actor);
        try
        {
            return await runMongoTransaction(
                async (transaction, ct) =>
                {
                    await deploymentTargets.InsertOneAsync(
                        transaction.Session,
                        deploymentTarget,
                        cancellationToken: ct);
                    await settings.InsertOneAsync(
                        transaction.Session,
                        DeploymentTargetSettings.Create(deploymentTarget.Id, deploymentTarget.CreatedAtUtc),
                        cancellationToken: ct);
                    await storeOutboxWrites(
                        transaction.Session,
                        [
                            OutboxWrite.Create(
                                new DeploymentTargetCatalogChangedEvent(
                                    deploymentTarget.Id,
                                    deploymentTarget.Revision)),
                        ],
                        ct);
                    await appendAuditRecord(
                        DeploymentTargetAudit.CreatedRecord(deploymentTarget, actor),
                        transaction.Session,
                        ct);
                    return transaction.Commit(deploymentTarget);
                },
                cancellationToken);
        }
        catch (MongoWriteException exception) when (IsAlreadyConnected(exception))
        {
            return new ClusterAlreadyConnected();
        }
    }

    // MongoDB reports the first index that refuses the write. With one target, each of them means the same.
    private bool IsAlreadyConnected(MongoWriteException exception)
    {
        var targets = deploymentTargets.CollectionNamespace.CollectionName;
        return MongoDuplicateKey.IsForIdIndex(exception, settings.CollectionNamespace.CollectionName) ||
            MongoDuplicateKey.IsForIdIndex(exception, targets) ||
            MongoDuplicateKey.IsForIndex(exception, DeploymentTargetIndexes.OnlyTarget, targets) ||
            MongoDuplicateKey.IsForIndex(exception, DeploymentTargetIndexes.TechnicalName, targets) ||
            MongoDuplicateKey.IsForIndex(exception, DeploymentTargetIndexes.ClusterIdentity, targets) ||
            MongoDuplicateKey.IsForIndex(exception, DeploymentTargetIndexes.ActivePublicBaseDomain, targets);
    }
}
