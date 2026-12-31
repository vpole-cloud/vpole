// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;
using Pole.Features.Secrets.Contracts;
using Pole.Retention;

namespace Pole.Features.SeaweedFS.Application.Services;

public sealed record SeaweedFSBucketTarget(
    SeaweedFSService Service,
    SeaweedFSBucket Bucket
);

public union SeaweedFSBucketTargetLoad(
    SeaweedFSBucketTarget,
    SeaweedFSNotFound,
    SeaweedFSConflict);

public union SeaweedFSBucketTransition(SeaweedFSBucket, SeaweedFSConflict);

/// <summary>
/// Bucket operations. Each one persists the bucket and the next instance revision in one transaction so the
/// deployment reconciles native bucket, identity and credential objects.
/// </summary>
public sealed class SeaweedFSBucketMutations(
    IMongoCollection<SeaweedFSBucket> buckets,
    SeaweedFSInstanceChanges changes,
    MongoRunTransaction transactions,
    PrepareManagedSecret prepareSecret,
    CreateBoundManagedSecret createSecret,
    ReadManagedSecret readSecret,
    RotateManagedSecret rotateSecret,
    IOptions<DeletedResourceSettings> settings,
    TimeProvider clock,
    AppendTenantAuditRecord appendAuditRecord
)
{
    private const string BucketNameIndex = "UX_SeaweedFSBuckets_Tenant_Service_Name";

    public async Task<SeaweedFSBucketCredentialOutcome> CreateAsync(
        string tenant,
        string id,
        string name,
        AuditActor actor,
        CancellationToken ct)
    {
        var secretId = ObjectId.GenerateNewId().ToString();
        var bucket = SeaweedFSBucket.Create(tenant, id, name, secretId);
        var prepared = await prepareSecret(
            SeaweedFSCredentials.Prepare(
                tenant,
                secretId,
                SeaweedFSCredentials.BucketOwner(id, bucket.Id),
                1,
                ManagedSecretSharingPolicy.Shareable),
            ct);
        if (prepared is not PreparedManagedSecret secret)
            return new SeaweedFSCredentialFailure();

        return await ResourceDeploymentRevisionRetry.RunAsync(
            token => AttemptCreateAsync(bucket, secret, actor, token),
            outcome => SeaweedFSConflict.DeploymentChanged.Equals(outcome.Value),
            ct);
    }

    private async Task<SeaweedFSBucketCredentialOutcome> AttemptCreateAsync(
        SeaweedFSBucket bucket,
        PreparedManagedSecret secret,
        AuditActor actor,
        CancellationToken ct)
    {
        var placement = await changes.LoadPlacementAsync(bucket.TenantId, bucket.SeaweedFSId, ct);

        return await transactions.InvokeOutcomeAsync<SeaweedFSBucketCredentialOutcome>(
            async (tx, token) =>
            {
                var loaded = await LoadActiveServiceAsync(
                    tx.Session,
                    bucket.TenantId,
                    bucket.SeaweedFSId,
                    placement,
                    token);
                if (loaded is SeaweedFSNotFound notFound)
                    return tx.Abort(notFound);
                if (loaded is SeaweedFSConflict unavailable)
                    return tx.Abort(unavailable);
                var service = (SeaweedFSService)loaded.Value;

                if (!await TryInsertAsync(tx.Session, bucket, token))
                    return tx.Abort(SeaweedFSConflict.BucketNameTaken);
                var created = await createSecret(
                    new(secret, service.ResourceGroupId, placement!.IsolationScopeId, placement.DeploymentId),
                    tx.Session,
                    token);
                if (created is not ManagedSecretMutationSucceeded)
                    return tx.Abort(new SeaweedFSCredentialFailure());

                var committed = await CommitAsync(
                    tx.Session,
                    service,
                    placement,
                    SeaweedFSChangeOperations.BucketCreated,
                    bucket,
                    token);
                if (committed is SeaweedFSConflict conflict)
                    return tx.Abort(conflict);
                await appendAuditRecord(
                    SeaweedFSAudit.BucketRecord(service, bucket, SeaweedFSAudit.BucketCreated, actor),
                    tx.Session,
                    token);
                return tx.Commit(bucket.ToDto());
            },
            ct);
    }

    public Task<SeaweedFSBucketLifecycleOutcome> DeleteAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => ChangeLifecycleAsync(
        tenant,
        id,
        bucketId,
        expectedRevision,
        SeaweedFSChangeOperations.BucketDeleted,
        SeaweedFSAudit.BucketDeletionRequested,
        actor,
        (bucket, now) => bucket.IsActive
            ? bucket.BeginDeletion(now, settings.Value.Retention)
            : SeaweedFSConflict.Lifecycle,
        ct);

    public Task<SeaweedFSBucketLifecycleOutcome> RestoreAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => ChangeLifecycleAsync(
        tenant,
        id,
        bucketId,
        expectedRevision,
        SeaweedFSChangeOperations.BucketRestored,
        SeaweedFSAudit.BucketRestored,
        actor,
        (bucket, now) => bucket.Lifecycle.IsRestorable(now)
            ? bucket.Restore(now)
            : SeaweedFSConflict.RestoreUnavailable,
        ct);

    /// <summary>A repeated request changes nothing. The retention job erases the data.</summary>
    public Task<SeaweedFSBucketLifecycleOutcome> EraseAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => ChangeLifecycleAsync(
        tenant,
        id,
        bucketId,
        expectedRevision,
        SeaweedFSChangeOperations.BucketErasureRequested,
        SeaweedFSAudit.BucketErasureRequested,
        actor,
        (bucket, now) => bucket.Lifecycle.IsRestorable(now) ? bucket.EraseNow(now) :
            bucket.Lifecycle.IsBeingErased(now) ? bucket : SeaweedFSConflict.EraseUnavailable,
        ct);

    public Task<SeaweedFSBucketCredentialOutcome> RotateCredentialsAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => ResourceDeploymentRevisionRetry.RunAsync(
        token => AttemptRotationAsync(tenant, id, bucketId, expectedRevision, actor, token),
        outcome => SeaweedFSConflict.DeploymentChanged.Equals(outcome.Value),
        ct);

    private async Task<SeaweedFSBucketCredentialOutcome> AttemptRotationAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct)
    {
        // A missing or finished bucket has no credential, so classify it before reading one. The transaction repeats
        // these checks against the state it changes.
        var candidate = await buckets.Find(SeaweedFSFilters.BucketById(tenant, id, bucketId)).FirstOrDefaultAsync(ct);
        if (candidate is null)
            return new SeaweedFSNotFound();
        if (candidate.Revision != expectedRevision)
            return SeaweedFSConflict.Revision;
        if (!candidate.IsActive)
            return SeaweedFSConflict.Lifecycle;

        var owner = SeaweedFSCredentials.BucketOwner(id, bucketId);
        if (await readSecret(tenant, owner, ct) is not ManagedSecretValues current)
            return new SeaweedFSCredentialFailure();
        var prepared = await prepareSecret(
            SeaweedFSCredentials.Prepare(
                tenant,
                current.SecretId,
                owner,
                checked(current.Version + 1),
                ManagedSecretSharingPolicy.Shareable),
            ct);
        if (prepared is not PreparedManagedSecret secret)
            return new SeaweedFSCredentialFailure();

        var placement = await changes.LoadPlacementAsync(tenant, id, ct);

        return await transactions.InvokeOutcomeAsync<SeaweedFSBucketCredentialOutcome>(
            async (tx, token) =>
            {
                var target = await LoadTargetAsync(
                    tx.Session,
                    tenant,
                    id,
                    bucketId,
                    expectedRevision,
                    placement,
                    token);
                if (target is SeaweedFSNotFound notFound)
                    return tx.Abort(notFound);
                if (target is SeaweedFSConflict unavailable)
                    return tx.Abort(unavailable);
                var (service, bucket) = (SeaweedFSBucketTarget)target.Value;
                if (!bucket.IsActive)
                    return tx.Abort(SeaweedFSConflict.Lifecycle);

                var rotated = bucket.RotateCredentials();
                if (!await TryReplaceAsync(tx.Session, bucket, rotated, token))
                    return tx.Abort(SeaweedFSConflict.Revision);
                if (await rotateSecret(new(secret, current.Version), tx.Session, token) is not
                    ManagedSecretMutationSucceeded)
                    return tx.Abort(new SeaweedFSCredentialFailure());

                var committed = await CommitAsync(
                    tx.Session,
                    service,
                    placement!,
                    SeaweedFSChangeOperations.BucketCredentialsRotated,
                    rotated,
                    token);
                if (committed is SeaweedFSConflict conflict)
                    return tx.Abort(conflict);
                await appendAuditRecord(
                    SeaweedFSAudit.BucketRecord(
                        service,
                        rotated,
                        SeaweedFSAudit.BucketCredentialsRotated,
                        actor,
                        SeaweedFSAudit.RotationChanges(current.Version)),
                    tx.Session,
                    token);
                return tx.Commit(rotated.ToDto());
            },
            ct);
    }

    private Task<SeaweedFSBucketLifecycleOutcome> ChangeLifecycleAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        string operation,
        string actionId,
        AuditActor actor,
        Func<SeaweedFSBucket, DateTime, SeaweedFSBucketTransition> transition,
        CancellationToken ct) => ResourceDeploymentRevisionRetry.RunAsync(
        token => AttemptLifecycleAsync(
            tenant,
            id,
            bucketId,
            expectedRevision,
            operation,
            actionId,
            actor,
            transition,
            token),
        outcome => SeaweedFSConflict.DeploymentChanged.Equals(outcome.Value),
        ct);

    private async Task<SeaweedFSBucketLifecycleOutcome> AttemptLifecycleAsync(
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        string operation,
        string actionId,
        AuditActor actor,
        Func<SeaweedFSBucket, DateTime, SeaweedFSBucketTransition> transition,
        CancellationToken ct)
    {
        var placement = await changes.LoadPlacementAsync(tenant, id, ct);

        return await transactions.InvokeOutcomeAsync<SeaweedFSBucketLifecycleOutcome>(
            async (tx, token) =>
            {
                var target = await LoadTargetAsync(
                    tx.Session,
                    tenant,
                    id,
                    bucketId,
                    expectedRevision,
                    placement,
                    token);
                if (target is SeaweedFSNotFound notFound)
                    return tx.Abort(notFound);
                if (target is SeaweedFSConflict unavailable)
                    return tx.Abort(unavailable);
                var (service, bucket) = (SeaweedFSBucketTarget)target.Value;

                var next = transition(bucket, clock.GetUtcNow().UtcDateTime);
                if (next is SeaweedFSConflict rejected)
                    return tx.Abort(rejected);
                var replacement = (SeaweedFSBucket)next.Value;
                if (replacement == bucket)
                    return tx.Abort(bucket.ToDto());
                if (!await TryReplaceAsync(tx.Session, bucket, replacement, token))
                    return tx.Abort(SeaweedFSConflict.Revision);

                var committed = await CommitAsync(tx.Session, service, placement!, operation, replacement, token);
                if (committed is SeaweedFSConflict conflict)
                    return tx.Abort(conflict);
                await appendAuditRecord(
                    SeaweedFSAudit.BucketRecord(service, replacement, actionId, actor),
                    tx.Session,
                    token);
                return tx.Commit(replacement.ToDto());
            },
            ct);
    }

    /// <summary>Bucket changes require an active, registered instance.</summary>
    private async Task<SeaweedFSInstanceLoad> LoadActiveServiceAsync(
        IClientSessionHandle session,
        string tenant,
        string id,
        PlacementSummaryDto? placement,
        CancellationToken ct)
    {
        var loaded = await changes.LoadAsync(session, tenant, id, placement, ct);
        if (loaded is not SeaweedFSService service)
            return loaded;
        if (await changes.FenceAsync(session, service, ct) is { } fenced)
            return fenced;
        return service.IsActive ? service : SeaweedFSConflict.Lifecycle;
    }

    private async Task<SeaweedFSBucketTargetLoad> LoadTargetAsync(
        IClientSessionHandle session,
        string tenant,
        string id,
        string bucketId,
        long expectedRevision,
        PlacementSummaryDto? placement,
        CancellationToken ct)
    {
        var loaded = await LoadActiveServiceAsync(session, tenant, id, placement, ct);
        if (loaded is SeaweedFSNotFound notFound)
            return notFound;
        if (loaded is SeaweedFSConflict unavailable)
            return unavailable;

        var bucket = await buckets.Find(session, SeaweedFSFilters.BucketById(tenant, id, bucketId))
            .FirstOrDefaultAsync(ct);
        if (bucket is null)
            return new SeaweedFSNotFound();
        if (bucket.Revision != expectedRevision)
            return SeaweedFSConflict.Revision;
        return new SeaweedFSBucketTarget((SeaweedFSService)loaded.Value, bucket);
    }

    private async Task<bool> TryInsertAsync(
        IClientSessionHandle session,
        SeaweedFSBucket bucket,
        CancellationToken ct)
    {
        try
        {
            await buckets.InsertOneAsync(session, bucket, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey &&
                                             ex.WriteError.Message.Contains(BucketNameIndex, StringComparison.Ordinal))
        {
            return false;
        }
    }

    private async Task<bool> TryReplaceAsync(
        IClientSessionHandle session,
        SeaweedFSBucket current,
        SeaweedFSBucket replacement,
        CancellationToken ct) =>
        (await buckets.ReplaceAtRevisionAsync(session, current, replacement, ct)).ModifiedCount == 1;

    private async Task<SeaweedFSConflict?> CommitAsync(
        IClientSessionHandle session,
        SeaweedFSService service,
        PlacementSummaryDto placement,
        string operation,
        SeaweedFSBucket bucket,
        CancellationToken ct)
    {
        var committed = await changes.CommitAsync(
            session,
            service,
            service.NextRevision(),
            placement,
            operation,
            bucket.Id,
            ct);
        return committed is SeaweedFSConflict conflict ? conflict : null;
    }
}
