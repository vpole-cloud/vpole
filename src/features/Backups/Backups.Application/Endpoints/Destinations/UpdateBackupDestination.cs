// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Common;
using Pole.Mediator;
using static Pole.Features.Backups.Application.Common.BackupCommandHttpMappings;

namespace Pole.Features.Backups.Application.Endpoints.Destinations;

public static class UpdateBackupDestinationEndpoint
{
    public static IEndpointRouteBuilder MapUpdateBackupDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut(
                "/destinations/{Name}",
                async (
                    IMediator mediator, [AsParameters] UpdateBackupDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        BackupSaved saved => Results.Ok(SavedBackupResponse.From(saved)),
                        BackupCommandError error => MapCommandError(error),
                    }))
            .WithName("Backups.UpdateBackupDestination")
            .WithDescription(
                "Confirms the storage of the destination with this name. Nothing of it can change after the creation, so " +
                "the same values change nothing and another value is refused with the name of its field. For new " +
                "credentials, give new values to the same Secret. With If-Match, only the version that a read returned " +
                "as its ETag is accepted; otherwise the answer is 412.")
            .Sends<ConfigureBackupDestination>()
            .WithoutAudit("The storage of a destination is fixed: an accepted update changes nothing.")
            .Produces<SavedBackupResponse>();
        return endpoints;
    }
}

public sealed record UpdateBackupDestinationRequest(
    [FromRoute] string Name,
    [FromBody] UpdateBackupDestinationBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureBackupDestination ToCommand() => new(
        TenantId,
        Name,
        Body.Endpoint,
        Body.Bucket,
        Body.Prefix,
        Body.Credentials,
        ResourceETag.ParseIfMatch(IfMatch));
}

/// <summary>An unknown field is refused, because an accepted one would look like a change of the destination.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateBackupDestinationBody(
    string Endpoint,
    string Bucket,
    string Prefix,
    BackupStorageCredentials Credentials
);
