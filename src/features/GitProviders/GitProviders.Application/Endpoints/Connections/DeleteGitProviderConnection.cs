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
using Pole.Features.GitProviders.Application.Connections;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.GitProviders.Application.Common.GitProviderHttpMappings;

namespace Pole.Features.GitProviders.Application.Endpoints.Connections;

[RequiresTenantPermission(GitProvidersPermissions.Manage)]
public sealed record DeleteGitProviderConnectionRequest(
    [FromRoute] string ConnectionId,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteGitProviderConnectionOutcome>, ITenantOperation;

public union DeleteGitProviderConnectionOutcome(
    string,
    GitProviderConnectionNotFound,
    GitProviderConnectionHasSourceRepositories,
    GitProviderConnectionHasGitOpsSources);

public sealed class DeleteGitProviderConnectionRequestValidator : AbstractValidator<DeleteGitProviderConnectionRequest>
{
    public DeleteGitProviderConnectionRequestValidator() =>
        RuleFor(request => request.ConnectionId).MongoObjectId("Git provider connection ID");
}

public sealed class DeleteGitProviderConnectionHandler(
    DeleteGitProviderConnection deleteGitProviderConnection
) : IMediatorOutcomeHandler<DeleteGitProviderConnectionRequest, DeleteGitProviderConnectionOutcome>
{
    public async Task<DeleteGitProviderConnectionOutcome> HandleAsync(
        DeleteGitProviderConnectionRequest request,
        CancellationToken cancellationToken = default)
    {
        var deleted = await deleteGitProviderConnection(
            request.TenantId,
            request.ConnectionId,
            GitProviderAudit.User(request.User),
            cancellationToken);
        return deleted switch
        {
            GitProviderConnectionDeleted => request.ConnectionId,
            GitProviderConnectionNotFound error => error,
            GitProviderConnectionHasSourceRepositories error => error,
            GitProviderConnectionHasGitOpsSources error => error,
        };
    }
}

public static class DeleteGitProviderConnectionEndpoint
{
    public static IEndpointRouteBuilder MapDeleteGitProviderConnectionEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{ConnectionId}",
                async (
                    IMediator mediator, [AsParameters] DeleteGitProviderConnectionRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        string _ => Results.NoContent(),
                        GitProviderConnectionNotFound error => MapConnectionNotFound(error),
                        GitProviderConnectionHasSourceRepositories error => MapConnectionHasSourceRepositories(error),
                        GitProviderConnectionHasGitOpsSources error => MapConnectionHasGitOpsSources(error),
                    });
                })
            .WithName("DeleteGitProviderConnection")
            .WithAuditActions(GitProviderAudit.ConnectionDeleted)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
