// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Services;

/// <summary>
///     Records a credential read and commits it before the credential leaves the handler. A failed write surfaces
///     as a server error and the credential is not returned.
/// </summary>
public sealed class SeaweedFSCredentialReveal(
    IMongoCollection<SeaweedFSService> services,
    IMongoCollection<SeaweedFSBucket> buckets,
    MongoRunTransaction transactions,
    FenceRegisteredResource fence,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<bool> RevealAsync(
        string tenant,
        string id,
        string? bucketId,
        long resourceRevision,
        AuditActor actor,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<bool>(
        async (tx, token) =>
        {
            if (await fence(new(tenant, SeaweedFSResourceDeployment.ResourceType, id), tx.Session, token) is null)
                return tx.Abort(false);
            var service = await services.Find(tx.Session, SeaweedFSFilters.ById(tenant, id)).FirstOrDefaultAsync(token);
            if (service?.Lifecycle is not ActiveSeaweedFSLifecycle)
                return tx.Abort(false);
            if (bucketId is null)
            {
                if (service.Revision != resourceRevision)
                    return tx.Abort(false);
                await appendAuditRecord(
                    SeaweedFSAudit.Record(service, SeaweedFSAudit.CredentialsRead, actor),
                    tx.Session,
                    token);
                return tx.Commit(true);
            }

            var bucket = await buckets.Find(tx.Session, SeaweedFSFilters.BucketById(tenant, id, bucketId))
                .FirstOrDefaultAsync(token);
            if (bucket?.Lifecycle is not ActiveSeaweedFSLifecycle || bucket.Revision != resourceRevision)
                return tx.Abort(false);
            await appendAuditRecord(
                SeaweedFSAudit.BucketRecord(service, bucket, SeaweedFSAudit.BucketCredentialsRead, actor),
                tx.Session,
                token);
            return tx.Commit(true);
        },
        ct);
}
