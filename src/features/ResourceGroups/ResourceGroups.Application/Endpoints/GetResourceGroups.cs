// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.ComponentModel;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Request;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.ResourceGroups.Application.Endpoints;

public static class GetResourceGroups
{
    public static IEndpointRouteBuilder MapGetResourceGroupsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    IMediator mediator, [AsParameters] GetResourceGroupsRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        PaginatedResponse<ResourceGroupDto> page => Results.Ok(page),
                    });
                })
            .WithName("GetResourceGroups")
            .WithSummary("Retrieves all resource groups.")
            .WithDescription("Retrieves a paginated list of resource groups in the selected tenant.")
            .Produces<PaginatedResponse<ResourceGroupDto>>();

        return app;
    }
}

[RequiresTenantPermission(ResourceGroupsPermissions.Read)]
public record GetResourceGroupsRequest : IMediatorRequest<GetResourceGroupsOutcome>, ITenantReadScopedOperation
{
    [FromQuery] [DefaultValue(1)] public int PageNumber { get; init; } = 1;
    [FromQuery] [DefaultValue(10)] public int PageSize { get; init; } = 10;
    [FromQuery] public string? Search { get; init; }
    [FromTenantHeader] public string TenantId { get; init; } = "";
}

public sealed class GetResourceGroupsHandler(
    LoadResourceGroupPage loadResourceGroupPage,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<GetResourceGroupsRequest, GetResourceGroupsOutcome>
{
    public async Task<GetResourceGroupsOutcome> HandleAsync(
        GetResourceGroupsRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = await loadResourceGroupPage(
            new ResourceGroupPageQuery(
                permissions.ReadScopeFor(request),
                request.PageNumber,
                request.PageSize,
                request.Search),
            cancellationToken);

        var statuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(
                TenantId: request.TenantId,
                Kind: "ResourceGroup",
                ResourceIds: page.Items.Select(item => item.ResourceGroup.Id).ToArray()),
            ct: cancellationToken);
        return new PaginatedResponse<ResourceGroupDto>(
            Items: page.Items.Select(x => x.ResourceGroup.ToDto(x.ResourceCount) with
            {
                GitOps = statuses.GetValueOrDefault(x.ResourceGroup.Id),
            }),
            TotalCount: page.TotalCount,
            PageNumber: request.PageNumber,
            PageSize: request.PageSize);
    }
}

public union GetResourceGroupsOutcome(PaginatedResponse<ResourceGroupDto>);

public class GetResourceGroupsRequestValidator : AbstractValidator<GetResourceGroupsRequest>
{
    public GetResourceGroupsRequestValidator()
    {
        this.ValidatePage(request => request.PageNumber, request => request.PageSize);
    }
}
