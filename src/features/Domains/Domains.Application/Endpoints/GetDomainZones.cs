// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Domains.Application.DomainZones;
using Pole.Features.Domains.Application.HostnameBindings;
using Pole.Features.GitOps.Contracts;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Domains.Application.Endpoints;

public static class GetDomainZones
{
    public static IEndpointRouteBuilder MapGetDomainZonesEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                        IMediator mediator, [AsParameters] GetDomainZonesRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        IReadOnlyList<DomainZoneListItemDto> zones => Results.Ok(zones),
                    }))
            .WithName("GetDomainZones")
            .Produces<IReadOnlyList<DomainZoneListItemDto>>();
        return app;
    }
}

[RequiresTenantPermission(DomainsPermissions.Read)]
public sealed record GetDomainZonesRequest(
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetDomainZonesOutcome>, ITenantOperation;

public union GetDomainZonesOutcome(IReadOnlyList<DomainZoneListItemDto>);

public sealed class GetDomainZonesRequestValidator : AbstractValidator<GetDomainZonesRequest>
{
    public GetDomainZonesRequestValidator()
    {
        RuleFor(request => request.TenantId).MongoObjectId(TenantHeaders.TenantId);
    }
}

public sealed class GetDomainZonesHandler(
    LoadTenantDomainZones loadTenantDomainZones,
    CountDomainZoneBindings countBindings,
    IGitOpsMutations git
) : IMediatorOutcomeHandler<GetDomainZonesRequest, GetDomainZonesOutcome>
{
    public async Task<GetDomainZonesOutcome> HandleAsync(
        GetDomainZonesRequest request,
        CancellationToken cancellationToken = default)
    {
        var zones = await loadTenantDomainZones(request.TenantId, cancellationToken);
        if (zones.Count == 0)
            return Array.Empty<DomainZoneListItemDto>();

        var zoneIds = zones.Select(item => item.Id).ToArray();
        var ownership = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(request.TenantId, "DomainZone", zoneIds),
            cancellationToken);
        var addressCounts = await countBindings(request.TenantId, zoneIds, cancellationToken);
        return zones.Select(zone => DomainZoneListItemDto.FromSnapshot(
                zone,
                ownership.GetValueOrDefault(zone.Id),
                addressCounts.GetValueOrDefault(zone.Id)))
            .ToArray();
    }
}
