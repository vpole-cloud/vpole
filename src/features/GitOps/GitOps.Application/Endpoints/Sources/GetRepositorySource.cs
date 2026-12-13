// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.GitOps.Application.Endpoints.Sources;

[RequiresTenantPermission(GitOpsPermissions.Read)]
public sealed record GetRepositorySourceRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetRepositorySourceOutcome>, ITenantOperation;

public union GetRepositorySourceOutcome(RepositorySourceView, GitSourceNotFound);

public sealed class GetRepositorySourceValidator : AbstractValidator<GetRepositorySourceRequest>
{
    public GetRepositorySourceValidator()
    {
        RuleFor(item => item.Id).MongoObjectId("Source ID");
    }
}

public sealed class GetRepositorySourceHandler(
    GitRepositoryQueries queries
) : IMediatorOutcomeHandler<GetRepositorySourceRequest, GetRepositorySourceOutcome>
{
    public async Task<GetRepositorySourceOutcome> HandleAsync(
        GetRepositorySourceRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenantId = ObjectId.Parse(request.TenantId).ToString();
        var sourceId = ObjectId.Parse(request.Id).ToString();

        var result = await queries.SourceAsync(tenantId, sourceId, cancellationToken);
        return result is null ? new GitSourceNotFound() : result;
    }
}

public static class GetRepositorySourceEndpoint
{
    public static IEndpointRouteBuilder MapGetRepositorySourceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] GetRepositorySourceRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    RepositorySourceView value => Results.Ok(value),
                    GitSourceNotFound missing => RepositoryHttpMappings.Map(missing),
                }))
            .WithName("GetRepositorySource")
            .Produces<RepositorySourceView>();
        return app;
    }
}
