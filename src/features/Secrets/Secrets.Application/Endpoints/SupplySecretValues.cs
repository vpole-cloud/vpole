// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Mediator;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

public static class SupplySecretValuesEndpoint
{
    public static IEndpointRouteBuilder MapSupplySecretValuesEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{Name}/values",
                async (
                    IMediator mediator, [AsParameters] SupplySecretValuesRequest request,
                    CancellationToken ct) => request.ToCommand() is { } command
                    ? (await mediator.Send(command, ct)).ToHttpResult(outcome => outcome switch
                    {
                        SecretSaved saved => Results.Ok(SavedSecretResponse.From(saved)),
                        SecretCommandError error => MapCommandError(error),
                    })
                    : VersionRequired)
            .WithName("SupplySecretValues")
            .WithDescription(
                "Replaces all values of the Secret with this name. If-Match must name the version that a read returned " +
                "as its ETag, because nobody can read the old values to restore them. Without a version the answer is " +
                "428, also for *; when the Secret has changed, it is 412.")
            .Sends<SupplySecretValues>()
            .WithAuditActions(SecretAudit.Rotated)
            .Produces<SavedSecretResponse>();

        return app;
    }
}

public sealed record SupplySecretValuesRequest(
    [FromRoute] string Name,
    [FromBody] SupplySecretValuesBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    /// <summary>Null when the request accepts any version.</summary>
    public SupplySecretValues? ToCommand() => ResourceETag.ParseIfMatch(IfMatch) is { } versions
        ? new SupplySecretValues(TenantId, Name, new SecretValues(Body.Values ?? []), versions)
        : null;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SupplySecretValuesBody(
    Dictionary<string, string>? Values
)
{
    public override string ToString() => "SupplySecretValuesBody([REDACTED])";
}
