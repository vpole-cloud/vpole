// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Backups.Application.Endpoints.Destinations;

[RequiresTenantPermission(BackupsPermissions.Read)]
public sealed record ListBackupDestinationsRequest(
    [FromTenantHeader] string TenantId
) : IMediatorRequest<ListBackupDestinationsOutcome>, ITenantReadScopedOperation;

public union ListBackupDestinationsOutcome(BackupDestinationDto[]);

public sealed class ListBackupDestinationsHandler(
    BackupDestinationQueries reads,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListBackupDestinationsRequest, ListBackupDestinationsOutcome>
{
    public async Task<ListBackupDestinationsOutcome> HandleAsync(
        ListBackupDestinationsRequest request,
        CancellationToken ct = default)
    {
        return await reads.DestinationsAsync(permissions.ReadScopeFor(request), ct);
    }
}

public static class ListBackupDestinationsEndpoint
{
    public static IEndpointRouteBuilder MapListBackupDestinations(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/destinations",
                async (
                    IMediator mediator, [AsParameters] ListBackupDestinationsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    BackupDestinationDto[] value => Results.Ok(value)
                }))
            .WithName("Backups.ListBackupDestinations")
            .Produces<BackupDestinationDto[]>();
        return endpoints;
    }
}
