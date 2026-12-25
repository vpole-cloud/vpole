// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Application.Catalog;
using Pole.Features.PrivateAccess.Application.Grants;
using Pole.Features.PrivateAccess.Contracts;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Contracts;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.PrivateAccess.Application.Endpoints;

/// <summary>The caller's own active grants in the tenant, whatever their role in each resource's group.</summary>
[RequiresTenantPermission(PrivateAccessPermissions.GrantsRead)]
public sealed record ListPrivateAccessGrantsRequest(
    [FromTenantHeader] string TenantId,
    [FromClaim(Claims.UserId)] ClaimValue SubjectUserId
) : IMediatorRequest<ListPrivateAccessGrantsOutcome>, ITenantOperation;

/// <summary>
///     The caller's grant with the names a person knows it by. <see cref="ResourceKind" /> is the short kind that the
///     lookup by name accepts, <see cref="ResourceName" /> is null once the resource is not registered, and
///     <see cref="EndpointName" /> is null while the endpoint is not served. <see cref="Available" /> says that the
///     route can be used now; it only informs, and opening a session makes its own checks.
/// </summary>
public sealed record OwnPrivateAccessGrantDto(
    string Id,
    string TenantId,
    string SubjectUserId,
    string ResourceType,
    string? ResourceKind,
    string ResourceId,
    string? ResourceName,
    string ResourceDeploymentId,
    string EndpointId,
    string? EndpointName,
    bool Available,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc,
    bool Revoked
);

public sealed record PrivateAccessGrantList(
    IReadOnlyList<OwnPrivateAccessGrantDto> Items
);

public union ListPrivateAccessGrantsOutcome(PrivateAccessGrantList, PrivateAccessSubjectMembershipRequired);

public sealed class ListPrivateAccessGrantsHandler(
    LoadOwnPrivateAccessGrants loadGrants,
    LoadTenantMember loadTenantMember,
    LoadRegisteredResources loadResources,
    LoadPrivateAccessGrantRoutes loadRoutes,
    PrivateAccessResourceNameCatalog kinds,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<ListPrivateAccessGrantsRequest, ListPrivateAccessGrantsOutcome>
{
    public async Task<ListPrivateAccessGrantsOutcome> HandleAsync(
        ListPrivateAccessGrantsRequest request,
        CancellationToken cancellationToken = default)
    {
        var subjectId = request.SubjectUserId.Value;
        if (await loadTenantMember(
                new LoadTenantMemberRequest(TenantId: request.TenantId, UserId: subjectId),
                cancellationToken: cancellationToken) is not TenantMemberSnapshot)
            return new PrivateAccessSubjectMembershipRequired();

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var found = await loadGrants(request.TenantId, subjectId, now, cancellationToken);
        var names = await LoadNamesAsync(request.TenantId, found, cancellationToken);
        var described = new Dictionary<string, OwnPrivateAccessGrantDto>(StringComparer.Ordinal);
        foreach (var sameType in found.GroupBy(grant => grant.ResourceType, StringComparer.Ordinal))
        {
            var resourceType = ResourceTypeId.Create(sameType.Key);
            var kind = kinds.FindKind(resourceType);
            var routes = await loadRoutes(request.TenantId, resourceType, sameType.ToArray(), cancellationToken);
            foreach (var grant in sameType)
                described.Add(
                    grant.Id,
                    grant.ToOwnDto(
                        kind,
                        names.GetValueOrDefault((grant.ResourceType, grant.ResourceId)),
                        routes.GetValueOrDefault((grant.ResourceId, grant.ResourceDeploymentId, grant.EndpointId))
                            ?.Endpoint.DisplayName));
        }

        return new PrivateAccessGrantList(found.Select(grant => described[grant.Id]).ToArray());
    }

    /// <summary>Only the resources of the caller's own grants are read, so no other name can reach the answer.</summary>
    private async Task<IReadOnlyDictionary<(string ResourceType, string ResourceId), string>> LoadNamesAsync(
        string tenantId,
        IReadOnlyList<PrivateAccessGrant> grants,
        CancellationToken cancellationToken)
    {
        var resources = await loadResources(
            new LoadRegisteredResourcesRequest(
                tenantId,
                grants.Select(grant => new RegisteredResourceIdentity(
                        ResourceTypeId.Create(grant.ResourceType),
                        grant.ResourceId))
                    .Distinct()
                    .ToArray()),
            cancellationToken);
        return resources.ToDictionary(
            resource => (resource.ResourceTypeId.Value, resource.ResourceId),
            resource => resource.DisplayName);
    }
}

public sealed class ListPrivateAccessGrantsValidator : AbstractValidator<ListPrivateAccessGrantsRequest>;

public static class ListPrivateAccessGrantsEndpoint
{
    public static IEndpointRouteBuilder MapListPrivateAccessGrantsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                        IMediator mediator, [AsParameters] ListPrivateAccessGrantsRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        PrivateAccessGrantList list => Results.Ok(list.Items),
                        PrivateAccessSubjectMembershipRequired error => PrivateAccessHttpProblemMappings.Map(error),
                    }))
            .WithName("ListPrivateAccessGrants")
            .Produces<IReadOnlyList<OwnPrivateAccessGrantDto>>();
        return app;
    }
}
