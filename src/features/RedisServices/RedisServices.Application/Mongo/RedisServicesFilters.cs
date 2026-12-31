// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Mongo;

internal static class RedisFilters
{
    public static FilterDefinition<Redis> VisibleToTenant(string tenantId) =>
        Builders<Redis>.Filter.ForTenant(tenantId);

    public static FilterDefinition<Redis> LifecycleDependencies(string tenant, string? group)
    {
        var filter = Builders<Redis>.Filter.Eq(item => item.TenantId, tenant);
        return group is null ? filter : filter & Builders<Redis>.Filter.Eq(item => item.ResourceGroupId, group);
    }

    /// <summary>A service the caller can see: within the read scope's tenant and groups.</summary>
    public static FilterDefinition<Redis> VisibleById(TenantReadScope scope, string redisId) =>
        Builders<Redis>.Filter.And(
            Builders<Redis>.Filter.ForReadScope(scope),
            Builders<Redis>.Filter.Eq(redis => redis.Id, redisId));

    /// <summary>The same visibility for a service that the caller names.</summary>
    public static FilterDefinition<Redis> VisibleByName(TenantReadScope scope, string name) =>
        Builders<Redis>.Filter.And(
            Builders<Redis>.Filter.ForReadScope(scope),
            Builders<Redis>.Filter.Eq(redis => redis.Name, name));

    public static FilterDefinition<Redis> ById(string tenantId, string redisId) => Builders<Redis>.Filter.And(
        VisibleToTenant(tenantId),
        Builders<Redis>.Filter.Eq(redis => redis.Id, redisId));

    public static FilterDefinition<Redis> ByIds(string tenantId, IReadOnlyCollection<string> redisIds) =>
        Builders<Redis>.Filter.And(VisibleToTenant(tenantId), Builders<Redis>.Filter.In(redis => redis.Id, redisIds));

    /// <summary>
    ///     The named services of all tenants. Only for a platform read that returns no data of a tenant, such as how
    ///     many deleted resources still use a compute profile.
    /// </summary>
    public static FilterDefinition<Redis> InAllTenants(IReadOnlyCollection<string> redisIds) =>
        Builders<Redis>.Filter.In(redis => redis.Id, redisIds);

    public static FilterDefinition<Redis> ByName(string tenantId, string name) => Builders<Redis>.Filter.And(
        VisibleToTenant(tenantId),
        Builders<Redis>.Filter.Eq(redis => redis.Name, name));

    public static FilterDefinition<Redis> AtRevision(Redis redis)
    {
        ArgumentNullException.ThrowIfNull(redis);
        return Builders<Redis>.Filter.And(
            ById(redis.TenantId, redis.Id),
            Builders<Redis>.Filter.Eq(candidate => candidate.Revision, redis.Revision));
    }

    public static FilterDefinition<Redis> AtPlanningVersion(Redis redis) => Builders<Redis>.Filter.And(
        AtRevision(redis),
        Builders<Redis>.Filter.Eq(candidate => candidate.PlanningFence, redis.PlanningFence));

    public static FilterDefinition<Redis> InLifecycle<TLifecycle>(string tenantId, string redisId)
        where TLifecycle : RedisLifecycle => Builders<Redis>.Filter.And(
        ById(tenantId, redisId),
        Builders<Redis>.Filter.OfType<RedisLifecycle, TLifecycle>(redis => redis.Lifecycle));

    /// <summary>Deleted services of all tenants whose deadline has passed and whose erasure has not started.</summary>
    public static FilterDefinition<Redis> PurgeDue(DateTime nowUtc, string? afterId)
    {
        var builder = Builders<Redis>.Filter;
        var due = builder.OfType<RedisLifecycle, DeletingRedisLifecycle>(redis => redis.Lifecycle) & builder.Lte(
            redis => ((DeletingRedisLifecycle)redis.Lifecycle).DeletionDeadlineUtc,
            nowUtc);
        return afterId is null ? due : due & builder.Gt(redis => redis.Id, afterId);
    }

    public static FilterDefinition<Redis> ForList(RedisListQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var builder = Builders<Redis>.Filter;
        var filters = new List<FilterDefinition<Redis>>
        {
            builder.ForReadScope(query.Scope),
        };
        if (!string.IsNullOrWhiteSpace(query.Search))
            filters.Add(builder.Regex(redis => redis.Name, new BsonRegularExpression(Regex.Escape(query.Search), "i")));

        return filters.Count == 1 ? filters[0] : builder.And(filters);
    }
}
