// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Features.Postgres.Contracts;
using Pole.Database;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.SeaweedFS.Application.Lifecycle;

public sealed record SeaweedFSRetentionProcessed;

public sealed record SeaweedFSRetentionConflict;

public union SeaweedFSRetentionOutcome(SeaweedFSRetentionProcessed, SeaweedFSRetentionConflict);

/// <summary>Retained documents are durable tombstones; external deletion always precedes finalization.</summary>
public sealed class SeaweedFSRetentionJob(
    IMongoCollection<SeaweedFSService> services,
    IMongoCollection<SeaweedFSBucket> buckets,
    MongoRunTransaction transactions,
    PurgeSeaweedFSBucketData purgeBucket,
    PurgePostgresManagedDatabase purgeMetadata,
    ReleaseManagedSecret releaseSecret,
    LoadResourceDeployment loadPlacement,
    RequestExactResourceDeploymentDeletion deleteDeployment,
    GetResourceDeploymentFinalizationReadiness readiness,
    PurgeDeletedResourceDeployments purgeDeployments,
    IResourceRegistrar registrar,
    FenceRegisteredResource fence,
    CascadeConnectionsForResourceDeletion cascadeConnections,
    IQuotaUsageRelease quotaRelease,
    StoreOutboxWrites outbox,
    IGitLifecycleCleanupProofRecorder cleanupProofs,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider clock,
    IOptions<SeaweedFSSettings> settings,
    ILogger<SeaweedFSRetentionJob> logger
)
{
    public async Task ProcessAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        string? after = null;
        // Background discovery intentionally spans tenants; each mutation uses the persisted tenant.
        while (true)
        {
            var page = await services.Find(SeaweedFSFilters.DueServices(now, after))
                .SortBy(x => x.Id)
                .Limit(100)
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
                break;
            foreach (var service in page)
                await IsolatedAsync(
                    service.TenantId,
                    service.Id,
                    () => BeginPurgeAsync(service, cancellationToken),
                    cancellationToken);
            after = page[^1].Id;
        }

        after = null;
        while (true)
        {
            var page = await buckets.Find(SeaweedFSFilters.DueBuckets(now, after))
                .SortBy(x => x.Id)
                .Limit(100)
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
                break;
            foreach (var bucket in page)
                await IsolatedAsync(
                    bucket.TenantId,
                    bucket.Id,
                    () => PurgeBucketAsync(bucket, cancellationToken),
                    cancellationToken);
            after = page[^1].Id;
        }

        after = null;
        while (true)
        {
            var page = await services.Find(SeaweedFSFilters.DueServices(now, after))
                .SortBy(x => x.Id)
                .Limit(100)
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
                break;
            foreach (var service in page)
                await IsolatedAsync(
                    service.TenantId,
                    service.Id,
                    () => FinalizeServiceAsync(service.TenantId, service.Id, cancellationToken),
                    cancellationToken);
            after = page[^1].Id;
        }
    }

    private async Task IsolatedAsync(
        string tenantId,
        string resourceId,
        Func<Task> operation,
        CancellationToken ct)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            ct.ThrowIfCancellationRequested();
            // Provider diagnostics can contain connection strings or response bodies; log identity and type only.
            logger.LogError(
                "SeaweedFS retention failed for tenant {TenantId}, resource {ResourceId}: {ErrorType}",
                tenantId,
                resourceId,
                error.GetType().FullName);
        }
    }

    private Task<SeaweedFSRetentionOutcome> BeginPurgeAsync(SeaweedFSService service, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<SeaweedFSRetentionOutcome>(
            async (tx, token) =>
            {
                if (service.Lifecycle is not DeletingSeaweedFSLifecycle)
                    return tx.Commit(new SeaweedFSRetentionProcessed());
                if (await fence(
                        new(service.TenantId, SeaweedFSResourceDeployment.ResourceType, service.Id),
                        tx.Session,
                        token) is null)
                    return tx.Abort(new SeaweedFSRetentionConflict());
                // The instance cannot be restored any more, so its suspended connections release their names.
                if (await cascadeConnections(
                        new CascadeConnectionsForResourceDeletionRequest(
                            service.TenantId,
                            SeaweedFSResourceDeployment.ResourceType,
                            service.Id),
                        tx.Session,
                        token) is ResourceConnectionCascadeConflict)
                    return tx.Abort(new SeaweedFSRetentionConflict());
                var replacement = service.BeginPurge();
                var replaced = await services.ReplaceAtRevisionAsync(tx.Session, service, replacement, token);
                if (replaced.ModifiedCount != 1)
                    return tx.Abort(new SeaweedFSRetentionConflict());
                await cleanupProofs.RecordDeletionStepAsync(service, replacement, tx.Session, token);
                var children = await buckets.Find(tx.Session, SeaweedFSFilters.Buckets(service.TenantId, service.Id))
                    .ToListAsync(token);
                var instancePurge = (PurgingSeaweedFSLifecycle)replacement.Lifecycle;
                // A bucket that was deleted earlier goes too, although its own deadline can be later after an "Erase now".
                var unpurged = children.Where(x =>
                    x.Lifecycle is not (DeletedSeaweedFSLifecycle or PurgingSeaweedFSLifecycle));
                foreach (var bucket in unpurged)
                {
                    var purging = bucket.BeginPurge(instancePurge);
                    if ((await buckets.ReplaceAtRevisionAsync(tx.Session, bucket, purging, token)).ModifiedCount != 1)
                        return tx.Abort(new SeaweedFSRetentionConflict());
                }

                await ChangedAsync(tx.Session, replacement, SeaweedFSChangeOperations.PurgeStarted, null, token);
                return tx.Commit(new SeaweedFSRetentionProcessed());
            },
            ct);

    private async Task PurgeBucketAsync(SeaweedFSBucket bucket, CancellationToken ct)
    {
        if (bucket.Lifecycle is DeletingSeaweedFSLifecycle)
        {
            if (!bucket.Lifecycle.IsPurgeDue(clock.GetUtcNow().UtcDateTime))
                return;
            var replacement = bucket.BeginPurge();
            var transitioned = await transactions.InvokeOutcomeAsync<SeaweedFSRetentionOutcome>(
                async (tx, token) =>
                {
                    var service = await services.Find(
                            tx.Session,
                            SeaweedFSFilters.ById(bucket.TenantId, bucket.SeaweedFSId))
                        .FirstOrDefaultAsync(token);
                    if (service is null)
                        return tx.Abort(new SeaweedFSRetentionConflict());
                    if ((await buckets.ReplaceAtRevisionAsync(tx.Session, bucket, replacement, token)).ModifiedCount !=
                        1)
                        return tx.Abort(new SeaweedFSRetentionConflict());
                    await ChangedAsync(
                        tx.Session,
                        service,
                        SeaweedFSChangeOperations.BucketPurgeStarted,
                        bucket.Id,
                        token);
                    return tx.Commit(new SeaweedFSRetentionProcessed());
                },
                ct);
            if (transitioned is SeaweedFSRetentionConflict)
                return;
            bucket = replacement;
        }

        if (bucket.Lifecycle is not PurgingSeaweedFSLifecycle)
            return;
        if (!await IsNativeCleanupExpiredAsync(bucket, ct))
        {
            var result = await purgeBucket(new(bucket.TenantId, bucket.SeaweedFSId, bucket.Id, bucket.Name), ct);
            if (result is SeaweedFSBucketPurgeRetryableFailure)
                return;
        }

        await transactions.InvokeOutcomeAsync<SeaweedFSRetentionOutcome>(
            async (tx, token) =>
            {
                var tombstone = bucket.Tombstone(clock.GetUtcNow().UtcDateTime);
                if ((await buckets.ReplaceAtRevisionAsync(tx.Session, bucket, tombstone, token)).ModifiedCount != 1)
                    return tx.Abort(new SeaweedFSRetentionConflict());
                var released = await releaseSecret(
                    new(bucket.TenantId, SeaweedFSCredentials.BucketOwner(bucket.SeaweedFSId, bucket.Id)),
                    tx.Session,
                    token);
                if (released is not (ManagedSecretMutationSucceeded or ManagedSecretUnavailable))
                    return tx.Abort(new SeaweedFSRetentionConflict());
                var service = await services
                    .Find(tx.Session, SeaweedFSFilters.ById(bucket.TenantId, bucket.SeaweedFSId))
                    .FirstOrDefaultAsync(token);
                if (service is not null)
                {
                    await ChangedAsync(tx.Session, service, SeaweedFSChangeOperations.BucketPurged, bucket.Id, token);
                    await appendAuditRecord(
                        SeaweedFSAudit.BucketRecord(
                            service,
                            tombstone,
                            SeaweedFSAudit.BucketPurged,
                            SeaweedFSAudit.Retention),
                        tx.Session,
                        token);
                }

                return tx.Commit(new SeaweedFSRetentionProcessed());
            },
            ct);
    }

    /// <summary>
    /// A bucket of an instance whose native cleanup deadline has passed is finished without the operator; the instance
    /// deletion removes its objects and destroys its volumes.
    /// </summary>
    private async Task<bool> IsNativeCleanupExpiredAsync(SeaweedFSBucket bucket, CancellationToken ct)
    {
        var service = await services.Find(SeaweedFSFilters.ById(bucket.TenantId, bucket.SeaweedFSId))
            .FirstOrDefaultAsync(ct);
        return service?.IsNativeCleanupExpired(clock.GetUtcNow().UtcDateTime, settings.Value.NativeCleanupTimeout) ==
            true;
    }

    /// <summary>
    /// Final purge: physical deletion is confirmed first, then any claimed external metadata is dropped, and only then
    /// are the name, credentials, registration and quota released.
    /// </summary>
    private async Task FinalizeServiceAsync(
        string tenant,
        string id,
        CancellationToken ct)
    {
        var candidate = await services.Find(SeaweedFSFilters.ById(tenant, id)).FirstOrDefaultAsync(ct);
        if (candidate?.Lifecycle is not PurgingSeaweedFSLifecycle)
            return;
        var placement = await loadPlacement(new(tenant, SeaweedFSResourceDeployment.ResourceType, id), ct);
        if (placement is null)
            return;

        if (!await ConfirmPhysicalDeletionAsync(tenant, id, placement, ct))
            return;
        // Filers and their operator resources are gone before dropping external metadata.
        if (!await PurgeExternalMetadataAsync(candidate, ct))
            return;
        await ReleaseAsync(tenant, id, ct);
    }

    /// <summary>Requests deployment deletion once every bucket is finished; true when it completed.</summary>
    private Task<bool> ConfirmPhysicalDeletionAsync(
        string tenant,
        string id,
        PlacementSummaryDto placement,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<bool>(
        async (tx, token) =>
        {
            var current = await services.Find(tx.Session, SeaweedFSFilters.ById(tenant, id)).FirstOrDefaultAsync(token);
            if (current?.Lifecycle is not PurgingSeaweedFSLifecycle)
                return tx.Abort(false);
            if (await fence(new(tenant, SeaweedFSResourceDeployment.ResourceType, id), tx.Session, token) is null)
                return tx.Abort(false);
            if (await buckets.Find(tx.Session, SeaweedFSFilters.UnfinishedBuckets(tenant, id)).AnyAsync(token))
                return tx.Commit(false);

            var state = await readiness(new(tenant, SeaweedFSResourceDeployment.ResourceType, id), tx.Session, token);
            if (state == ResourceDeploymentFinalizationReadiness.Ready)
                return tx.Commit(true);
            if (placement.DesiredOperation == ResourceDeploymentDesiredOperation.Delete)
                return tx.Commit(false);

            var requested = await deleteDeployment(
                new(
                    tenant,
                    SeaweedFSResourceDeployment.ResourceType,
                    id,
                    placement.DeploymentId,
                    placement.DeploymentRevision,
                    placement.Compute.Profile,
                    ResourceRevision: current.Revision),
                tx.Session,
                token);
            return requested is ResourceDeploymentMutationError ? tx.Abort(false) : tx.Commit(false);
        },
        ct);

    private async Task<bool> PurgeExternalMetadataAsync(SeaweedFSService service, CancellationToken ct)
    {
        if (service.Spec.Metadata is not ExistingPostgresSeaweedFSMetadata)
            return true;
        var purged = await purgeMetadata(
            new(service.TenantId, new(SeaweedFSResourceDeployment.ResourceType.Value, service.Id)),
            ct);
        return purged is PostgresManagedDatabasePurged;
    }

    private Task<SeaweedFSRetentionOutcome> ReleaseAsync(
        string tenant,
        string id,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<SeaweedFSRetentionOutcome>(
        async (tx, token) =>
        {
            var service = await services.Find(tx.Session, SeaweedFSFilters.ById(tenant, id)).FirstOrDefaultAsync(token);
            if (service?.Lifecycle is not PurgingSeaweedFSLifecycle)
                return tx.Commit(new SeaweedFSRetentionProcessed());
            if (await buckets.Find(tx.Session, SeaweedFSFilters.UnfinishedBuckets(tenant, id)).AnyAsync(token))
                return tx.Commit(new SeaweedFSRetentionProcessed());
            var resource = new FenceRegisteredResourceRequest(tenant, SeaweedFSResourceDeployment.ResourceType, id);
            if (await readiness(new(tenant, SeaweedFSResourceDeployment.ResourceType, id), tx.Session, token) !=
                ResourceDeploymentFinalizationReadiness.Ready || await fence(resource, tx.Session, token) is null)
                return tx.Abort(new SeaweedFSRetentionConflict());

            var tombstone = service.Tombstone(clock.GetUtcNow().UtcDateTime);
            if ((await services.ReplaceAtRevisionAsync(tx.Session, service, tombstone, token)).ModifiedCount != 1)
                return tx.Abort(new SeaweedFSRetentionConflict());

            var released = await releaseSecret(new(tenant, SeaweedFSCredentials.AdminOwner(id)), tx.Session, token);
            if (released is not (ManagedSecretMutationSucceeded or ManagedSecretUnavailable))
                return tx.Abort(new SeaweedFSRetentionConflict());
            var unregister = await registrar.UnregisterAsync(
                new(tenant, service.ResourceGroupId, SeaweedFSResourceDeployment.ResourceType, id),
                tx.Session,
                token);
            if (unregister is ResourceRegistrationMutationError)
                return tx.Abort(new SeaweedFSRetentionConflict());
            var purged = await purgeDeployments(
                new(tenant, SeaweedFSResourceDeployment.ResourceType, id),
                tx.Session,
                token);
            if (purged is ResourceDeploymentFinalizationConflict)
                return tx.Abort(new SeaweedFSRetentionConflict());

            var charge = service.QuotaCharge;
            await quotaRelease.ReleaseAsync(
                new ReleaseQuotaUsageRequest<SeaweedFSQuotaInput>(
                    tenant,
                    new(charge.CpuMillis, charge.MemoryMi, charge.Instances, charge.StorageGb)),
                tx.Session,
                token);
            await ChangedAsync(tx.Session, tombstone, SeaweedFSChangeOperations.Purged, null, token);
            await appendAuditRecord(
                SeaweedFSAudit.Record(tombstone, SeaweedFSAudit.Purged, SeaweedFSAudit.Retention),
                tx.Session,
                token);
            return tx.Commit(new SeaweedFSRetentionProcessed());
        },
        ct);

    private Task ChangedAsync(
        IClientSessionHandle session,
        SeaweedFSService service,
        string operation,
        string? bucketId,
        CancellationToken ct) => outbox(session, [SeaweedFSInstanceChanges.Changed(service, operation, bucketId)], ct);
}
