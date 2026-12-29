// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Values;
using Pole.Mediator;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

/// <summary>
///     The body names the group and the scope like a <c>Secret</c> manifest. A user always gives the values, and their
///     keys are the keys of the Secret; only a manifest declares keys without values.
/// </summary>
public static class CreateSecretEndpoint
{
    public static IEndpointRouteBuilder MapCreateSecretEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                    IMediator mediator, [AsParameters] CreateSecretRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        SecretSaved saved => Results.Created(
                            $"/api/v1/secrets/{saved.SecretId}",
                            SavedSecretResponse.From(saved)),
                        SecretCommandError error => MapCommandError(error),
                    }))
            .WithName("CreateSecret")
            .WithDescription(
                "Creates a Secret with its values in the resource group with the given name. Without an isolation scope " +
                "it belongs to the default scope of the group. No read returns the values.")
            .Sends<CreateSecret>()
            .WithAuditActions(SecretAudit.Created)
            .Produces<SavedSecretResponse>(StatusCodes.Status201Created);

        return app;
    }
}

public sealed record CreateSecretRequest(
    [FromBody] CreateSecretBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateSecret ToCommand()
    {
        var values = Body.Values ?? [];
        return new CreateSecret(
            TenantId,
            Body.Name,
            Body.ResourceGroup,
            Body.Purpose,
            [.. values.Keys],
            new SecretValues(values),
            Body.IsolationScope);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateSecretBody(
    string Name,
    string ResourceGroup,
    string Purpose,
    Dictionary<string, string>? Values,
    string? IsolationScope = null
)
{
    public override string ToString() => "CreateSecretBody([REDACTED])";
}
