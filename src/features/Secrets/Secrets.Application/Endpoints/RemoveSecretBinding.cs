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

public static class RemoveSecretBindingEndpoint
{
    public static IEndpointRouteBuilder MapRemoveSecretBindingEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Name}/bindings/{Binding}",
                async (
                    IMediator mediator, [AsParameters] RemoveSecretBindingRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        SecretSaved => Results.NoContent(),
                        SecretCommandError error => MapCommandError(error),
                    }))
            .WithName("RemoveSecretBinding")
            .WithDescription(
                "Removes the binding with this name from the Secret, also while a workload uses it. With If-Match, only the " +
                "version of the Secret that a read returned as its ETag is changed; otherwise the answer is 412.")
            .Sends<RemoveSecretBinding>()
            .WithAuditActions(SecretAudit.Detached)
            .Produces(StatusCodes.Status204NoContent);

        return app;
    }
}

public sealed record RemoveSecretBindingRequest(
    [FromRoute] string Name,
    [FromRoute] string Binding,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public RemoveSecretBinding ToCommand() => new(TenantId, Name, Binding, ResourceETag.ParseIfMatch(IfMatch));
}
