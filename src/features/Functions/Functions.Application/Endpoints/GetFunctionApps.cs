// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Request;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Functions.Application.Endpoints;

public static class GetFunctionApps
{
    public static IEndpointRouteBuilder MapGetFunctionAppsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    IMediator mediator, [AsParameters] GetFunctionAppsRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        PaginatedResponse<FunctionAppDto> page => Results.Ok(page),
                    });
                })
            .WithName("GetFunctionApps")
            .Produces<PaginatedResponse<FunctionAppDto>>();
        return app;
    }
}

[RequiresTenantPermission(FunctionsPermissions.Read)]
public sealed record GetFunctionAppsRequest
    : PaginatedRequest, IMediatorRequest<GetFunctionAppsOutcome>, ITenantReadScopedOperation
{
    [FromQuery] public string? Search { get; init; }
    [FromQuery] public string? ResourceGroupId { get; init; }
    [FromTenantHeader] public string TenantId { get; init; } = "";
}

public sealed class GetFunctionAppsRequestValidator : AbstractValidator<GetFunctionAppsRequest>
{
    public GetFunctionAppsRequestValidator()
    {
        this.ValidatePage(request => request.PageNumber, request => request.PageSize);
    }
}

public sealed class GetFunctionAppsHandler(
    LoadFunctionAppPage loadFunctionAppPage,
    LoadFunctionHandlerCounts loadFunctionHandlerCounts,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<GetFunctionAppsRequest, GetFunctionAppsOutcome>
{
    public async Task<GetFunctionAppsOutcome> HandleAsync(
        GetFunctionAppsRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = await loadFunctionAppPage(
            new FunctionAppListQuery(
                permissions.ReadScopeFor(request).Narrow(request.ResourceGroupId),
                request.Search,
                request.PageNumber,
                request.PageSize),
            cancellationToken);
        var statuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(
                request.TenantId,
                "FunctionApp",
                page.Items.Select(item => item.Id).ToArray()),
            cancellationToken);
        var handlerCounts = await loadFunctionHandlerCounts(request.TenantId, page.Items, cancellationToken);
        return new PaginatedResponse<FunctionAppDto>(
            page.Items.Select(app => app.ToDto() with
            {
                GitOps = statuses.GetValueOrDefault(app.Id),
                HandlerCounts = handlerCounts.GetValueOrDefault(app.Id),
            }),
            page.TotalCount,
            request.PageNumber,
            request.PageSize);
    }
}

public union GetFunctionAppsOutcome(PaginatedResponse<FunctionAppDto>);
