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
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Revisions;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.Functions.Application.Common.FunctionAppHttpMappings;

namespace Pole.Features.Functions.Application.Endpoints;

public static class GetFunctionRevisions
{
    public static IEndpointRouteBuilder MapGetFunctionRevisionsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}/revisions",
                async (
                    IMediator mediator, [AsParameters] GetFunctionRevisionsRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        IReadOnlyList<FunctionRevisionDto> revisions => Results.Ok(revisions),
                        FunctionAppNotFound notFound => MapNotFound(notFound),
                    });
                })
            .WithName("GetFunctionRevisions")
            .Produces<IReadOnlyList<FunctionRevisionDto>>();
        return app;
    }
}

[RequiresTenantPermission(FunctionsPermissions.Read)]
public sealed record GetFunctionRevisionsRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetFunctionRevisionsOutcome>, ITenantResourceByIdOperation<FunctionApp>;

public union GetFunctionRevisionsOutcome(IReadOnlyList<FunctionRevisionDto>, FunctionAppNotFound);

public sealed class GetFunctionRevisionsHandler(
    LoadFunctionAppById loadFunctionAppById,
    LoadFunctionAppRevisions loadFunctionAppRevisions,
    DescribeFunctionRevisions describeRevisions
) : IMediatorOutcomeHandler<GetFunctionRevisionsRequest, GetFunctionRevisionsOutcome>
{
    public async Task<GetFunctionRevisionsOutcome> HandleAsync(
        GetFunctionRevisionsRequest request,
        CancellationToken cancellationToken = default)
    {
        var functionApp = await loadFunctionAppById(request.TenantId, request.Id, cancellationToken);
        if (functionApp is null)
            return new FunctionAppNotFound(request.Id);

        var revisions = await loadFunctionAppRevisions(functionApp, cancellationToken);
        return new GetFunctionRevisionsOutcome(
            await describeRevisions.InvokeAsync(functionApp.TenantId, revisions, cancellationToken));
    }
}

public sealed class GetFunctionRevisionsRequestValidator : AbstractValidator<GetFunctionRevisionsRequest>
{
    public GetFunctionRevisionsRequestValidator() => RuleFor(request => request.Id).MongoObjectId("Function App ID");
}
