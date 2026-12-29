// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Secrets.Application.Commands;
using Pole.Mediator;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

/// <summary>The purpose and the keys. Values have their own route, because only they need <c>If-Match</c>.</summary>
public static class UpdateSecretEndpoint
{
    public static IEndpointRouteBuilder MapUpdateSecretEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{Name}",
                async (
                    IMediator mediator, [AsParameters] UpdateSecretRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        SecretSaved saved => Results.Ok(SavedSecretResponse.From(saved)),
                        SecretCommandError error => MapCommandError(error),
                    }))
            .WithName("UpdateSecret")
            .WithDescription(
                "Changes the purpose and the keys of the Secret with this name. With If-Match, only the version that a " +
                "read returned as its ETag is changed; otherwise the answer is 412.")
            .Sends<ConfigureSecret>()
            .WithAuditActions(SecretAudit.Updated)
            .Produces<SavedSecretResponse>();

        return app;
    }
}

public sealed record UpdateSecretRequest(
    [FromRoute] string Name,
    [FromBody] UpdateSecretBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureSecret ToCommand() => new(
        TenantId,
        Name,
        Body.Purpose,
        Body.Keys,
        ResourceETag.ParseIfMatch(IfMatch));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateSecretBody(
    string Purpose,
    ImmutableHashSet<string> Keys
);
