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
using Pole.Features.GitOps.Contracts;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.Functions.Application.Common.FunctionAppHttpMappings;

namespace Pole.Features.Functions.Application.Endpoints;

public static class GetFunctionAppById
{
    public static IEndpointRouteBuilder MapGetFunctionAppByIdEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] GetFunctionAppByIdRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        FunctionAppDetailsDto details => Results.Ok(details)
                            .WithETag(new ResourceVersion(details.FunctionApp.Id, details.FunctionApp.Revision)),
                        FunctionAppNotFound notFound => MapNotFound(notFound),
                    });
                })
            .WithName("GetFunctionAppById")
            .WithDescription("Gets a Function App by its ID. The ETag is its version.")
            .Produces<FunctionAppDetailsDto>();
        return app;
    }
}

[RequiresTenantPermission(FunctionsPermissions.Read)]
public sealed record GetFunctionAppByIdRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetFunctionAppByIdOutcome>, ITenantResourceByIdOperation<FunctionApp>;

public union GetFunctionAppByIdOutcome(FunctionAppDetailsDto, FunctionAppNotFound);

public sealed class GetFunctionAppByIdHandler(
    LoadFunctionAppById loadFunctionAppById,
    LoadFunctionAppRevisionReferences loadFunctionAppRevisionReferences,
    DescribeFunctionRevisions describeRevisions,
    IGitOpsMutations git,
    FunctionPublicAddress publicAddress
) : IMediatorOutcomeHandler<GetFunctionAppByIdRequest, GetFunctionAppByIdOutcome>
{
    public async Task<GetFunctionAppByIdOutcome> HandleAsync(
        GetFunctionAppByIdRequest request,
        CancellationToken cancellationToken = default)
    {
        var functionApp = await loadFunctionAppById(request.TenantId, request.Id, cancellationToken);
        if (functionApp is null)
            return new FunctionAppNotFound(request.Id);

        var references = await loadFunctionAppRevisionReferences(functionApp, cancellationToken);
        var shown = await describeRevisions.InvokeAsync(
            functionApp.TenantId,
            new[] { references.ActiveRevision, references.PendingRevision }.OfType<FunctionRevision>().ToArray(),
            cancellationToken);
        var counted = references.ActiveRevision ?? references.LatestConfiguration;
        return new FunctionAppDetailsDto(
            functionApp.ToDto() with
            {
                GitOps = await git.StatusAsync(
                    new LoadGitResourceStatusRequest(functionApp.TenantId, "FunctionApp", functionApp.Id),
                    cancellationToken),
                HandlerCounts = counted is null
                    ? null
                    : FunctionHandlerCountsDto.Create(
                        counted.RevisionNumber,
                        counted == references.ActiveRevision,
                        counted.Spec.Handlers),
            },
            shown.SingleOrDefault(revision => revision.Id == functionApp.ActiveRevisionId),
            shown.SingleOrDefault(revision => revision.Id == functionApp.PendingRevisionId),
            publicAddress.Of(functionApp));
    }
}

public sealed class GetFunctionAppByIdRequestValidator : AbstractValidator<GetFunctionAppByIdRequest>
{
    public GetFunctionAppByIdRequestValidator() => RuleFor(request => request.Id).MongoObjectId("Function App ID");
}
