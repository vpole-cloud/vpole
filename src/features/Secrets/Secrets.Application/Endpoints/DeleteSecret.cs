// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Secrets.Application.Commands;
using Pole.Mediator;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

public static class DeleteSecretEndpoint
{
    public static IEndpointRouteBuilder MapDeleteSecretEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Name}",
                async (
                    IMediator mediator, [AsParameters] DeleteSecretRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        SecretSaved => Results.NoContent(),
                        SecretCommandError error => MapCommandError(error),
                    }))
            .WithName("DeleteSecret")
            .WithDescription(
                "Deletes the Secret with this name and all its values. A Secret that still has bindings is not deleted. " +
                "With If-Match, only the version that a read returned as its ETag is deleted; otherwise the answer is 412.")
            .Sends<DeleteSecret>()
            .WithAuditActions(SecretAudit.Deleted)
            .Produces(StatusCodes.Status204NoContent);

        return app;
    }
}

public sealed record DeleteSecretRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public DeleteSecret ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}
