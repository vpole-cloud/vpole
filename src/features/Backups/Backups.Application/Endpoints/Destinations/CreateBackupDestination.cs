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

public static class CreateBackupDestinationEndpoint
{
    public static IEndpointRouteBuilder MapCreateBackupDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
                "/destinations",
                async (
                    IMediator mediator, [AsParameters] CreateBackupDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request.ToCommand(), ct)).ToHttpResult(outcome =>
                    outcome switch
                    {
                        BackupSaved saved => Results.Created(
                            $"/api/v1/backups/destinations/{saved.Id}",
                            SavedBackupResponse.From(saved)),
                        BackupCommandError error => MapCommandError(error),
                    }))
            .WithName("Backups.CreateBackupDestination")
            .WithDescription(
                "Connects an existing S3 bucket in the resource group with the given name. Without an isolation scope the " +
                "destination belongs to the default scope of the group. It gets access to the two named keys of the " +
                "Secret, which needs the permission to change that Secret.")
            .Sends<CreateBackupDestination>()
            .WithAuditActions(BackupAudit.DestinationCreated)
            .Produces<SavedBackupResponse>(StatusCodes.Status201Created);
        return endpoints;
    }
}

public sealed record CreateBackupDestinationRequest(
    [FromBody] CreateBackupDestinationBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateBackupDestination ToCommand() => new(
        TenantId,
        Body.Name,
        Body.ResourceGroup,
        Body.Endpoint,
        Body.Bucket,
        Body.Prefix,
        Body.Credentials,
        Body.IsolationScope);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateBackupDestinationBody(
    string Name,
    string ResourceGroup,
    string Endpoint,
    string Bucket,
    string Prefix,
    BackupStorageCredentials Credentials,
    string? IsolationScope = null
);
