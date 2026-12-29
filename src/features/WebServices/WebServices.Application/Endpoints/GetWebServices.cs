// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Request;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Queries;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.WebServices.Application.Endpoints;

public static class GetWebServices
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGetWebServicesEndpoint()
        {
            app.MapGet(
                    "/",
                    async (
                        IMediator mediator, [AsParameters] GetWebServicesRequest request,
                        CancellationToken cancellationToken) =>
                    {
                        var result = await mediator.Send(request, cancellationToken);
                        return result.ToHttpResult(outcome => outcome switch
                        {
                            PaginatedResponse<WebServiceDto> page => Results.Ok(page),
                        });
                    })
                .WithName("GetWebServices")
                .WithSummary("Retrieves all web services.")
                .WithDescription("Fetches a paginated list of web services in the selected tenant.")
                .Produces<PaginatedResponse<WebServiceDto>>();

            return app;
        }
    }
}

public sealed class GetWebServicesRequestValidator : AbstractValidator<GetWebServicesRequest>
{
    public GetWebServicesRequestValidator()
    {
        this.ValidatePage(request => request.PageNumber, request => request.PageSize);
    }
}

public sealed class GetWebServicesHandler(
    LoadWebServicePage loadWebServicePage,
    LoadWebServiceReferenceNames loadNames,
    LoadResourceDeploymentSets loadResourceDeploymentSets,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<GetWebServicesRequest, GetWebServicesOutcome>
{
    public async Task<GetWebServicesOutcome> HandleAsync(
        GetWebServicesRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = await loadWebServicePage(
            new WebServiceListQuery(
                permissions.ReadScopeFor(request).Narrow(request.ResourceGroupId),
                request.Search,
                request.PageNumber,
                request.PageSize),
            cancellationToken);
        var placements = await loadResourceDeploymentSets(
            new LoadResourceDeploymentSetsRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceIds: page.Items.Select(service => service.Id).ToArray()),
            cancellationToken: cancellationToken);

        var statuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(
                TenantId: request.TenantId,
                Kind: "WebService",
                ResourceIds: page.Items.Select(item => item.Id).ToArray()),
            ct: cancellationToken);
        var names = await loadNames.LoadAsync(
            request.TenantId,
            page.Items.Select(service => service.Spec).ToArray(),
            cancellationToken);
        return new PaginatedResponse<WebServiceDto>(
            Items: page.Items.Select(service =>
                service.ToDto(names, placements.GetValueOrDefault(service.Id)?.SingleOrDefault()) with
                {
                    GitOps = statuses.GetValueOrDefault(service.Id),
                }),
            TotalCount: page.TotalCount,
            PageNumber: request.PageNumber,
            PageSize: request.PageSize);
    }
}

public union GetWebServicesOutcome(PaginatedResponse<WebServiceDto>);

[RequiresTenantPermission(WebServicesPermissions.Read)]
public record GetWebServicesRequest
    : PaginatedRequest, IMediatorRequest<GetWebServicesOutcome>, ITenantReadScopedOperation
{
    [FromQuery] public string? ResourceGroupId { get; init; }
    [FromQuery] public string? Search { get; init; }
    [FromTenantHeader] public string TenantId { get; init; } = "";
}
