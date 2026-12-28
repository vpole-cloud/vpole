// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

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

public static class DeleteBackupDestinationEndpoint
{
    public static IEndpointRouteBuilder MapDeleteBackupDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(
                "/destinations/{Name}",
                async (
                    IMediator mediator, [AsParameters] DeleteBackupDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        BackupSaved => Results.NoContent(),
                        BackupCommandError error => MapCommandError(error),
                    }))
            .WithName("Backups.DeleteBackupDestination")
            .WithDescription(
                "Disconnects the destination with this name. The files in the bucket stay. While an archive refers to it, " +
                "also an old one, it is not deleted. With If-Match, only the version that a read returned as its ETag " +
                "is deleted; otherwise the answer is 412.")
            .Sends<DeleteBackupDestination>()
            .WithAuditActions(BackupAudit.DestinationDeleted)
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}

public sealed record DeleteBackupDestinationRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public DeleteBackupDestination ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}
