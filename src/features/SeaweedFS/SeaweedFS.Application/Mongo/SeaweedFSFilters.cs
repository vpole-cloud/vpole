// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Mongo;

internal static class SeaweedFSFilters
{
    public static FilterDefinition<SeaweedFSService> ById(string tenantId, string id) =>
        Builders<SeaweedFSService>.Filter.ForTenant(tenantId) & Builders<SeaweedFSService>.Filter.Eq(x => x.Id, id);

    /// <summary>
    ///     The named services of all tenants. Only for a platform read that returns no data of a tenant, such as how
    ///     many deleted resources still use a compute profile.
    /// </summary>
    public static FilterDefinition<SeaweedFSService> InAllTenants(IReadOnlyCollection<string> serviceIds) =>
        Builders<SeaweedFSService>.Filter.In(service => service.Id, serviceIds);

    public static FilterDefinition<SeaweedFSBucket> Buckets(string tenantId, string serviceId) =>
        Builders<SeaweedFSBucket>.Filter.ForTenant(tenantId) &
        Builders<SeaweedFSBucket>.Filter.Eq(x => x.SeaweedFSId, serviceId);

    public static FilterDefinition<SeaweedFSService> DueServices(DateTime now, string? afterId)
    {
        var f = Builders<SeaweedFSService>.Filter;
        var due = (f.OfType<SeaweedFSLifecycle, DeletingSeaweedFSLifecycle>(x => x.Lifecycle) & f.Lte(
            x => ((DeletingSeaweedFSLifecycle)x.Lifecycle).DeletionDeadlineUtc,
            now)) | f.OfType<SeaweedFSLifecycle, PurgingSeaweedFSLifecycle>(x => x.Lifecycle);
        return afterId is null ? due : due & f.Gt(x => x.Id, afterId);
    }

    public static FilterDefinition<SeaweedFSBucket> DueBuckets(DateTime now, string? afterId)
    {
        var f = Builders<SeaweedFSBucket>.Filter;
        var due = (f.OfType<SeaweedFSLifecycle, DeletingSeaweedFSLifecycle>(x => x.Lifecycle) & f.Lte(
            x => ((DeletingSeaweedFSLifecycle)x.Lifecycle).DeletionDeadlineUtc,
            now)) | f.OfType<SeaweedFSLifecycle, PurgingSeaweedFSLifecycle>(x => x.Lifecycle);
        return afterId is null ? due : due & f.Gt(x => x.Id, afterId);
    }

    public static FilterDefinition<SeaweedFSBucket> BucketById(
        string tenant,
        string serviceId,
        string bucketId) => Buckets(tenant, serviceId) & Builders<SeaweedFSBucket>.Filter.Eq(x => x.Id, bucketId);

    /// <summary>Matches the exact business revision and GitOps planning fence that were read.</summary>
    public static FilterDefinition<SeaweedFSService> AtRevision(SeaweedFSService service) =>
        ById(service.TenantId, service.Id) & Builders<SeaweedFSService>.Filter.Eq(x => x.Revision, service.Revision) &
        Builders<SeaweedFSService>.Filter.Eq(x => x.PlanningFence, service.PlanningFence);

    public static FilterDefinition<SeaweedFSService> ByName(string tenantId, string name) =>
        Builders<SeaweedFSService>.Filter.ForTenant(tenantId) &
        Builders<SeaweedFSService>.Filter.Eq(item => item.Name, name) &
        Builders<SeaweedFSService>.Filter.Eq(item => item.ReservesName, true);

    public static FilterDefinition<SeaweedFSService> LifecycleDependencies(string tenantId, string? resourceGroupId)
    {
        var f = Builders<SeaweedFSService>.Filter;
        var filter = f.ForTenant(tenantId) & f.Eq(item => item.ReservesName, true);
        return resourceGroupId is null ? filter : filter & f.Eq(item => item.ResourceGroupId, resourceGroupId);
    }

    public static FilterDefinition<SeaweedFSBucket> BucketAtRevision(SeaweedFSBucket bucket) => BucketAtRevision(
        bucket.TenantId,
        bucket.SeaweedFSId,
        bucket.Id,
        bucket.Revision);

    public static FilterDefinition<SeaweedFSBucket> BucketAtRevision(
        string tenant,
        string serviceId,
        string bucketId,
        long revision) => BucketById(tenant, serviceId, bucketId) &
        Builders<SeaweedFSBucket>.Filter.Eq(x => x.Revision, revision);

    public static FilterDefinition<SeaweedFSBucket> UnfinishedBuckets(string tenant, string serviceId) =>
        Buckets(tenant, serviceId) & Builders<SeaweedFSBucket>.Filter.Not(
            Builders<SeaweedFSBucket>.Filter.OfType<SeaweedFSLifecycle, DeletedSeaweedFSLifecycle>(x => x.Lifecycle));

    /// <summary>An instance the caller can see: within the read scope's tenant and groups.</summary>
    public static FilterDefinition<SeaweedFSService> VisibleById(TenantReadScope scope, string id) =>
        Builders<SeaweedFSService>.Filter.ForReadScope(scope) & Builders<SeaweedFSService>.Filter.Eq(x => x.Id, id);

    /// <summary>
    ///     The instance that holds the name, if the caller can see it. An instance that waits for its purge still holds
    ///     its name, so it can be restored by name; a purged one has released it.
    /// </summary>
    public static FilterDefinition<SeaweedFSService> VisibleByName(TenantReadScope scope, string name) =>
        Builders<SeaweedFSService>.Filter.ForReadScope(scope) &
        Builders<SeaweedFSService>.Filter.Eq(x => x.Name, name) &
        Builders<SeaweedFSService>.Filter.Eq(x => x.ReservesName, true);

    /// <summary>The user-facing list: instances that reserve their name, in the read scope's tenant and groups.</summary>
    public static FilterDefinition<SeaweedFSService> PublicList(TenantReadScope scope, string? search)
    {
        var f = Builders<SeaweedFSService>.Filter;
        var filter = f.ForReadScope(scope) & f.Eq(x => x.ReservesName, true);
        if (!string.IsNullOrWhiteSpace(search))
            filter &= f.Regex(
                x => x.Name,
                new MongoDB.Bson.BsonRegularExpression(
                    "^" + System.Text.RegularExpressions.Regex.Escape(search.Trim().ToLowerInvariant())));
        return filter;
    }

    public static FilterDefinition<SeaweedFSService> ByIds(string tenantId, IReadOnlyCollection<string> ids) =>
        Builders<SeaweedFSService>.Filter.ForTenant(tenantId) &
        Builders<SeaweedFSService>.Filter.In(item => item.Id, ids);

    public static FilterDefinition<SeaweedFSService> ActiveByName(string tenantId, string name) =>
        Builders<SeaweedFSService>.Filter.ForTenant(tenantId) &
        Builders<SeaweedFSService>.Filter.Eq(item => item.Name, name) &
        Builders<SeaweedFSService>.Filter.OfType<SeaweedFSLifecycle, ActiveSeaweedFSLifecycle>(item => item.Lifecycle);
}
