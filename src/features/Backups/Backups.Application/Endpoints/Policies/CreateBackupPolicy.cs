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
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using static Pole.Features.Backups.Application.Common.BackupCommandHttpMappings;

namespace Pole.Features.Backups.Application.Endpoints.Policies;

public static class CreateBackupPolicyEndpoint
{
    public static IEndpointRouteBuilder MapCreateBackupPolicy(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
                "/policies",
                async (
                    IMediator mediator, [AsParameters] CreateBackupPolicyRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        BackupSaved saved => Results.Created(
                            $"/api/v1/backups/policies/{saved.Id}",
                            SavedBackupResponse.From(saved)),
                        BackupCommandError error => MapCommandError(error),
                    }))
            .WithName("Backups.CreateBackupPolicy")
            .WithDescription(
                "Backs up a database, given by its kind and name, to the destination with the given name. A database has " +
                "one policy, and both belong to one resource group and isolation scope. The first copy is made at the " +
                "next scheduled time.")
            .Sends<CreateBackupPolicy>()
            .WithAuditActions(BackupAudit.PolicyCreated)
            .Produces<SavedBackupResponse>(StatusCodes.Status201Created);
        return endpoints;
    }
}

public sealed record CreateBackupPolicyRequest(
    [FromBody] CreateBackupPolicyBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateBackupPolicy ToCommand() => new(
        TenantId,
        Body.Name,
        Body.Service,
        Body.Destination,
        Body.Schedule,
        Body.RetentionDays,
        Body.Suspended);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateBackupPolicyBody(
    string Name,
    ResourceReference Service,
    string Destination,
    string Schedule,
    int RetentionDays,
    bool Suspended = false
);
