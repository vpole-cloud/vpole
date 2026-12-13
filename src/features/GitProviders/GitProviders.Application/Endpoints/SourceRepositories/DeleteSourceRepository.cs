// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Repositories;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.GitProviders.Application.Common.GitProviderHttpMappings;

namespace Pole.Features.GitProviders.Application.Endpoints.SourceRepositories;

[RequiresTenantPermission(GitProvidersPermissions.Manage)]
public sealed record DeleteSourceRepositoryRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteSourceRepositoryOutcome>, ITenantOperation;

public union DeleteSourceRepositoryOutcome(
    string,
    SourceRepositoryNotFound,
    SourceRepositoryHasBuildConfiguration,
    SourceRepositoryGitOwned);

public sealed class DeleteSourceRepositoryRequestValidator : AbstractValidator<DeleteSourceRepositoryRequest>
{
    public DeleteSourceRepositoryRequestValidator() =>
        RuleFor(request => request.Id).MongoObjectId("Source repository ID");
}

public sealed class DeleteSourceRepositoryHandler(
    DeleteSourceRepository deleteSourceRepository
) : IMediatorOutcomeHandler<DeleteSourceRepositoryRequest, DeleteSourceRepositoryOutcome>
{
    public async Task<DeleteSourceRepositoryOutcome> HandleAsync(
        DeleteSourceRepositoryRequest request,
        CancellationToken cancellationToken = default)
    {
        var deleted = await deleteSourceRepository(
            request.TenantId,
            request.Id,
            GitProviderAudit.User(request.User),
            cancellationToken);
        return deleted switch
        {
            SourceRepositoryDeleted => request.Id,
            SourceRepositoryNotFound error => error,
            SourceRepositoryHasBuildConfiguration conflict => conflict,
            SourceRepositoryGitOwned conflict => conflict,
        };
    }
}

public static class DeleteSourceRepositoryEndpoint
{
    public static IEndpointRouteBuilder MapDeleteSourceRepositoryEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] DeleteSourceRepositoryRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        string _ => Results.NoContent(),
                        SourceRepositoryNotFound error => MapSourceRepositoryNotFound(error),
                        SourceRepositoryHasBuildConfiguration error => MapSourceRepositoryHasBuildConfiguration(error),
                        SourceRepositoryGitOwned error => MapSourceRepositoryGitOwned(error),
                    });
                })
            .WithName("DeleteSourceRepository")
            .WithAuditActions(GitProviderAudit.RepositoryRemoved)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
