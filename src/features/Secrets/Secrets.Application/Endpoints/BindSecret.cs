// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Commands;
using Pole.Mediator;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

/// <summary>Like a <c>SecretBinding</c> manifest, the body has the binding's own name and names the consumer by kind and name.</summary>
public static class BindSecretEndpoint
{
    public static IEndpointRouteBuilder MapBindSecretEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Name}/bindings",
                async (
                    IMediator mediator, [AsParameters] BindSecretRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        SecretSaved saved => Results.Ok(SavedSecretResponse.From(saved)),
                        SecretCommandError error => MapCommandError(error),
                    }))
            .WithName("BindSecret")
            .WithDescription(
                "Lets a consumer, such as a WebService, use the Secret with this name. Without key mappings the consumer " +
                "gets every key under its own name. The user needs the write permission for the consumer too. With " +
                "If-Match, only the version that a read returned as its ETag is changed; otherwise the answer is 412.")
            .Sends<BindSecret>()
            .WithAuditActions(SecretAudit.Bound)
            .Produces<SavedSecretResponse>();

        return app;
    }
}

public sealed record BindSecretRequest(
    [FromRoute] string Name,
    [FromBody] BindSecretBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public BindSecret ToCommand() => new(
        TenantId,
        Name,
        Body.Name,
        Body.Consumer,
        Body.KeyMappings ?? ImmutableDictionary<string, string>.Empty,
        ExpectedVersions: ResourceETag.ParseIfMatch(IfMatch));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BindSecretBody(
    string Name,
    ResourceReference Consumer,
    ImmutableDictionary<string, string>? KeyMappings = null
);
