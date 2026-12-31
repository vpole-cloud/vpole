// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Auditing;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.RedisServices.Application.Lifecycle;

public sealed record RedisDeletionFinalizationConflict(
    string RedisId
);

public sealed record RedisDeletionFinalized;

public union FinalizeRedisDeletionOutcome(RedisDeletionFinalized, RedisDeletionFinalizationConflict);

public delegate Task<FinalizeRedisDeletionOutcome> FinalizeRedisDeletion(
    string tenantId,
    string redisId,
    CancellationToken cancellationToken = default);

internal sealed class MongoFinalizeRedisDeletion(
    IMongoCollection<Redis> redisServices,
    GetResourceDeploymentFinalizationReadiness getDeploymentReadiness,
    PurgeDeletedResourceDeployments purgeDeployments,
    IResourceRegistrar resourceRegistrar,
    IQuotaUsageRelease quotaRelease,
    AppendTenantAuditRecord appendAuditRecord,
    RunMongoOutcomeTransaction<FinalizeRedisDeletionOutcome> runMongoTransaction,
    StoreOutboxWrites storeOutboxWrites
)
{
    public Task<FinalizeRedisDeletionOutcome> InvokeAsync(
        string tenantId,
        string redisId,
        CancellationToken cancellationToken = default) => runMongoTransaction(
        async (transaction, transactionCancellationToken) =>
        {
            RedisPersistenceGuards.EnsureIdentity(tenantId, redisId);
            var redisFilter = RedisFilters.InLifecycle<PurgingRedisLifecycle>(tenantId, redisId);
            var redis = await redisServices.Find(transaction.Session, redisFilter)
                .FirstOrDefaultAsync(transactionCancellationToken);
            if (redis is null)
                return transaction.Commit(new RedisDeletionFinalized());

            var readiness = await getDeploymentReadiness(
                new GetResourceDeploymentFinalizationReadinessRequest(
                    TenantId: tenantId,
                    ResourceType: RedisResourceDeployment.ResourceType,
                    ResourceId: redisId),
                session: transaction.Session,
                cancellationToken: transactionCancellationToken);
            if (readiness is not ResourceDeploymentFinalizationReadiness.Ready)
                return transaction.Commit(new RedisDeletionFinalized());

            var deleted = await redisServices.DeleteOneAsync(
                transaction.Session,
                filter: redisFilter,
                cancellationToken: transactionCancellationToken);
            if (deleted.DeletedCount != 1)
                return transaction.Abort(new RedisDeletionFinalizationConflict(redisId));

            var registration = await resourceRegistrar.UnregisterAsync(
                new UnregisterResourceRequest(
                    TenantId: tenantId,
                    ResourceGroupId: redis.ResourceGroupId,
                    ResourceTypeId: RedisResourceDeployment.ResourceType,
                    ResourceId: redisId),
                session: transaction.Session,
                cancellationToken: transactionCancellationToken);
            if (registration is ResourceRegistrationMutationError)
                return transaction.Abort(new RedisDeletionFinalizationConflict(redisId));

            var purge = await purgeDeployments(
                new PurgeDeletedResourceDeploymentsRequest(
                    TenantId: tenantId,
                    ResourceType: RedisResourceDeployment.ResourceType,
                    ResourceId: redisId),
                session: transaction.Session,
                cancellationToken: transactionCancellationToken);
            if (purge is ResourceDeploymentFinalizationConflict)
                return transaction.Abort(new RedisDeletionFinalizationConflict(redisId));
            // The deletion released everything else.
            await quotaRelease.ReleaseAsync(
                new ReleaseQuotaUsageRequest<RedisQuotaInput>(
                    tenantId,
                    RedisQuotaInput.Stopped(redis.Spec.Storage.SizeGb)),
                transaction.Session,
                transactionCancellationToken);
            await appendAuditRecord(RedisAudit.PurgedRecord(redis), transaction.Session, transactionCancellationToken);
            await storeOutboxWrites(
                transaction.Session,
                [OutboxWrite.Create(redis.ToDeleteEvent())],
                transactionCancellationToken);
            return transaction.Commit(new RedisDeletionFinalized());
        },
        cancellationToken);
}

public sealed class FinalizeRedisServiceDeletionConsumer(
    FinalizeRedisDeletion finalizeRedisDeletion
) : IConsumer<ResourceDeploymentDeletedEvent>
{
    public async Task Consume(ConsumeContext<ResourceDeploymentDeletedEvent> context)
    {
        var message = context.Message;
        if (!string.Equals(message.ResourceType, RedisResourceDeployment.ResourceType.Value, StringComparison.Ordinal))
            return;

        var result = await finalizeRedisDeletion(
            message.EventCore.TenantId,
            message.ResourceId,
            context.CancellationToken);
        if (result is RedisDeletionFinalizationConflict conflict)
            throw new InvalidOperationException($"Redis deletion finalization conflicted for '{conflict.RedisId}'.");
    }
}
