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

namespace Pole.Features.Backups.Application.Endpoints.Policies;

public static class DeleteBackupPolicyEndpoint
{
    public static IEndpointRouteBuilder MapDeleteBackupPolicy(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(
                "/policies/{Name}",
                async (
                    IMediator mediator, [AsParameters] DeleteBackupPolicyRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        BackupSaved => Results.NoContent(),
                        BackupCommandError error => MapCommandError(error),
                    }))
            .WithName("Backups.DeleteBackupPolicy")
            .WithDescription(
                "Stops the backups of a database by the name of their policy. The policy disappears after its running " +
                "copies finish. The copies stay and can be restored. With If-Match, only the version that a read " +
                "returned as its ETag is stopped; otherwise the answer is 412.")
            .Sends<DeleteBackupPolicy>()
            .WithAuditActions(BackupAudit.PolicyDeletionRequested)
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}

public sealed record DeleteBackupPolicyRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public DeleteBackupPolicy ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}
