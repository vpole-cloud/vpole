// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Mongo;

internal static class WebServiceFilters
{
    public static FilterDefinition<WebService> AtRevision(
        string tenantId,
        string resourceId,
        long revision) => ById(tenantId, resourceId) & Builders<WebService>.Filter.Eq(item => item.Revision, revision);

    public static FilterDefinition<WebService> AtPlanningVersion(WebService service) => AtRevision(service) &
        Builders<WebService>.Filter.Eq(item => item.PlanningFence, service.PlanningFence);

    public static FilterDefinition<WebService> ByTechnicalName(string tenantId, string name) =>
        Builders<WebService>.Filter.ForTenant(tenantId) & Named(name);

    /// <summary>A service the caller can see, by its name. Names are unique without regard to case.</summary>
    public static FilterDefinition<WebService> VisibleByName(TenantReadScope scope, string name) =>
        Builders<WebService>.Filter.ForReadScope(scope) & Named(name);

    private static FilterDefinition<WebService> Named(string name) => Builders<WebService>.Filter.Regex(
        item => item.Name,
        new BsonRegularExpression("^" + Regex.Escape(name) + "$", "i"));

    public static FilterDefinition<WebService> VisibleToTenant(string tenantId) =>
        Builders<WebService>.Filter.ForTenant(tenantId);

    public static FilterDefinition<WebService> ForList(WebServiceListQuery query)
    {
        var filter = Builders<WebService>.Filter.ForReadScope(query.Scope);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var name = Builders<WebService>.Filter.Regex(
                item => item.Name,
                new BsonRegularExpression($".*{Regex.Escape(query.Search)}.*", "i"));
            filter &= ObjectId.TryParse(query.Search, out _)
                ? Builders<WebService>.Filter.Or(name, Builders<WebService>.Filter.Eq(item => item.Id, query.Search))
                : name;
        }

        return filter;
    }

    public static FilterDefinition<WebService> ById(string tenantId, string webServiceId) =>
        Builders<WebService>.Filter.And(
            VisibleToTenant(tenantId),
            Builders<WebService>.Filter.Eq(item => item.Id, webServiceId));

    public static FilterDefinition<WebService> VisibleById(TenantReadScope scope, string webServiceId) =>
        Builders<WebService>.Filter.And(
            Builders<WebService>.Filter.ForReadScope(scope),
            Builders<WebService>.Filter.Eq(item => item.Id, webServiceId));

    public static FilterDefinition<WebService> ByIds(string tenantId, IReadOnlyCollection<string> webServiceIds) =>
        Builders<WebService>.Filter.And(
            VisibleToTenant(tenantId),
            Builders<WebService>.Filter.In(item => item.Id, webServiceIds));

    public static FilterDefinition<WebService> AtRevision(WebService webService) => Builders<WebService>.Filter.And(
        ById(webService.TenantId, webService.Id),
        Builders<WebService>.Filter.Eq(item => item.Revision, webService.Revision));

    public static FilterDefinition<WebService> PrivateActiveRevision(
        string tenantId,
        string webServiceId,
        long activeRevision) => Builders<WebService>.Filter.And(
        ById(tenantId, webServiceId),
        Builders<WebService>.Filter.Eq(item => item.ActiveRevision, activeRevision),
        Builders<WebService>.Filter.Eq(item => item.Exposure.Mode, WebServiceExposureMode.Private));

    public static FilterDefinition<WebService> InLifecycle<TLifecycle>(string tenantId, string webServiceId)
        where TLifecycle : WebServiceLifecycle => Builders<WebService>.Filter.And(
        ById(tenantId, webServiceId),
        Builders<WebService>.Filter.OfType<WebServiceLifecycle, TLifecycle>(item => item.Lifecycle));
}

internal static class WebServiceReleaseFilters
{
    public static FilterDefinition<WebServiceRelease> ByWebService(string tenantId, string webServiceId) =>
        Builders<WebServiceRelease>.Filter.And(
            Builders<WebServiceRelease>.Filter.ForTenant(tenantId),
            Builders<WebServiceRelease>.Filter.Eq(item => item.WebServiceId, webServiceId));

    public static FilterDefinition<WebServiceRelease> OlderThan(
        string tenantId,
        string webServiceId,
        long? revision) => revision is { } before
        ? ByWebService(tenantId, webServiceId) &
        Builders<WebServiceRelease>.Filter.Lt(item => item.ResourceRevision, before)
        : ByWebService(tenantId, webServiceId);

    public static FilterDefinition<WebServiceRelease> FromBuilds(
        string tenantId,
        string webServiceId,
        IReadOnlyCollection<string> buildIds) => ByWebService(tenantId, webServiceId) &
        Builders<WebServiceRelease>.Filter.In(
            item => ((SourceBuildReleaseProvenance)item.Provenance!).BuildJobId,
            buildIds);

    /// <summary>A change has the ID of its build, or of its release when there was no build.</summary>
    public static FilterDefinition<WebServiceRelease> ByChange(
        string tenantId,
        string webServiceId,
        string changeId) => ByWebService(tenantId, webServiceId) &
        (Builders<WebServiceRelease>.Filter.Eq(item => item.Id, changeId) | FromBuilds(
            tenantId,
            webServiceId,
            [changeId]));

    public static FilterDefinition<WebServiceRelease> SucceededRevision(
        string tenantId,
        string webServiceId,
        long revision) => Builders<WebServiceRelease>.Filter.And(
        ByWebService(tenantId, webServiceId),
        Builders<WebServiceRelease>.Filter.Eq(item => item.ResourceRevision, revision),
        Builders<WebServiceRelease>.Filter.Eq(item => item.Outcome, WebServiceReleaseOutcome.Succeeded));

    public static FilterDefinition<WebServiceRelease> PendingDeployment(
        string tenantId,
        string webServiceId,
        string resourceDeploymentId,
        long resourceRevision,
        long deploymentGeneration) => Builders<WebServiceRelease>.Filter.And(
        ByWebService(tenantId, webServiceId),
        Builders<WebServiceRelease>.Filter.Eq(item => item.Outcome, WebServiceReleaseOutcome.Pending),
        ForDeployment(resourceDeploymentId, resourceRevision, deploymentGeneration),
        Builders<WebServiceRelease>.Filter.Eq(
            item => item.Deployment.Outcome,
            WebServiceReleaseDeploymentOutcome.Pending));

    public static FilterDefinition<WebServiceRelease> PendingForWebService(string tenantId, string webServiceId) =>
        Builders<WebServiceRelease>.Filter.And(
            ByWebService(tenantId, webServiceId),
            Builders<WebServiceRelease>.Filter.Eq(item => item.Outcome, WebServiceReleaseOutcome.Pending));

    public static FilterDefinition<WebServiceRelease> CompletionCas(
        string releaseId,
        WebServiceReleaseOutcome expectedOutcome) => Builders<WebServiceRelease>.Filter.And(
        Builders<WebServiceRelease>.Filter.Eq(item => item.Id, releaseId),
        Builders<WebServiceRelease>.Filter.Eq(item => item.Outcome, expectedOutcome));

    public static FilterDefinition<WebServiceRelease> DeploymentSnapshot(
        string tenantId,
        string webServiceId,
        string resourceDeploymentId,
        long resourceRevision,
        long deploymentGeneration) => Builders<WebServiceRelease>.Filter.And(
        ByWebService(tenantId, webServiceId),
        ForDeployment(resourceDeploymentId, resourceRevision, deploymentGeneration));

    private static FilterDefinition<WebServiceRelease> ForDeployment(
        string resourceDeploymentId,
        long resourceRevision,
        long deploymentGeneration) => Builders<WebServiceRelease>.Filter.And(
        Builders<WebServiceRelease>.Filter.Eq(item => item.Deployment.ResourceDeploymentId, resourceDeploymentId),
        Builders<WebServiceRelease>.Filter.Eq(item => item.Deployment.ResourceRevision, resourceRevision),
        Builders<WebServiceRelease>.Filter.Eq(item => item.Deployment.DeploymentGeneration, deploymentGeneration));
}

internal static class WebServiceDeploymentTokenFilters
{
    public static FilterDefinition<WebServiceDeploymentToken> ByWebService(string tenantId, string webServiceId) =>
        Builders<WebServiceDeploymentToken>.Filter.And(
            Builders<WebServiceDeploymentToken>.Filter.ForTenant(tenantId),
            Builders<WebServiceDeploymentToken>.Filter.Eq(item => item.WebServiceId, webServiceId));

    public static FilterDefinition<WebServiceDeploymentToken> ById(
        string tenantId,
        string webServiceId,
        string tokenId) => Builders<WebServiceDeploymentToken>.Filter.And(
        ByWebService(tenantId, webServiceId),
        Builders<WebServiceDeploymentToken>.Filter.Eq(item => item.Id, tokenId));

    public static FilterDefinition<WebServiceDeploymentToken> ActiveById(
        string tenantId,
        string webServiceId,
        string tokenId) => Builders<WebServiceDeploymentToken>.Filter.And(
        ById(tenantId, webServiceId, tokenId),
        Builders<WebServiceDeploymentToken>.Filter.Eq(item => item.RevokedAtUtc, null));

    // The unguessable token establishes tenant context; all subsequent access is tenant fenced.
    public static FilterDefinition<WebServiceDeploymentToken> ByTokenHash(string tokenHash) =>
        Builders<WebServiceDeploymentToken>.Filter.Eq(item => item.TokenHash, tokenHash);
}
