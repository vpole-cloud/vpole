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

namespace Pole.Features.Backups.Application.Endpoints.Policies;

public static class UpdateBackupPolicyEndpoint
{
    public static IEndpointRouteBuilder MapUpdateBackupPolicy(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut(
                "/policies/{Name}",
                async (
                    IMediator mediator, [AsParameters] UpdateBackupPolicyRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        BackupSaved saved => Results.Ok(SavedBackupResponse.From(saved)),
                        BackupCommandError error => MapCommandError(error),
                    }))
            .WithName("Backups.UpdateBackupPolicy")
            .WithDescription(
                "Changes the destination, the schedule and the retention of the policy with this name. Another " +
                "destination gets the next copy at the next scheduled time. The copies in the previous one stay there, " +
                "can be restored and are no longer removed by the retention. With If-Match, only the version that a " +
                "read returned as its ETag is changed; otherwise the answer is 412.")
            .Sends<ConfigureBackupPolicy>()
            .WithAuditActions(BackupAudit.PolicyUpdated)
            .Produces<SavedBackupResponse>();
        return endpoints;
    }
}

public sealed record UpdateBackupPolicyRequest(
    [FromRoute] string Name,
    [FromBody] UpdateBackupPolicyBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureBackupPolicy ToCommand() => new(
        TenantId,
        Name,
        Body.Destination,
        Body.Schedule,
        Body.RetentionDays,
        Body.Suspended,
        ResourceETag.ParseIfMatch(IfMatch));
}

/// <summary>
///     The database of a policy never changes, so a request that names one is refused as unknown. A request must say
///     whether the schedule is suspended: a default would resume a paused schedule without a word.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateBackupPolicyBody(
    string Destination,
    string Schedule,
    int RetentionDays,
    [property: JsonRequired] bool Suspended
);
