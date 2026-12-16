// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.Backups.Application.Common.BackupArchiveHttpMappings;

namespace Pole.Features.Backups.Application.Endpoints.Archives;

[RequiresTenantPermission(BackupsPermissions.ArchivesForget)]
public sealed record ForgetBackupArchiveRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string Id,
    [FromQuery] bool Confirmed,
    CurrentUser User
) : IMediatorRequest<ForgetBackupArchiveOutcome>, ITenantResourceByIdOperation<BackupArchive>;

public union ForgetBackupArchiveOutcome(
    BackupArchiveForgotten,
    BackupArchiveMissing,
    BackupArchiveInUse,
    ArchivePlacementConflict);

public sealed class ForgetBackupArchiveValidator : AbstractValidator<ForgetBackupArchiveRequest>
{
    public ForgetBackupArchiveValidator()
    {
        RuleFor(r => r.Id).MongoObjectId("Archive ID");
        RuleFor(r => r.Confirmed).Equal(true);
    }
}

public sealed class ForgetBackupArchiveHandler(
    ForgetRetiredArchive archives
) : IMediatorOutcomeHandler<ForgetBackupArchiveRequest, ForgetBackupArchiveOutcome>
{
    public async Task<ForgetBackupArchiveOutcome> HandleAsync(
        ForgetBackupArchiveRequest request,
        CancellationToken ct = default)
    {
        return (await archives.ExecuteAsync(request.TenantId, request.Id, BackupAudit.User(request.User), ct)) switch
        {
            BackupArchiveForgotten forgotten => forgotten,
            BackupArchiveMissing missing => missing,
            BackupArchiveInUse used => used,
            ArchivePlacementConflict conflict => conflict
        };
    }
}

public static class ForgetBackupArchiveEndpoint
{
    public static IEndpointRouteBuilder MapForgetBackupArchive(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(
                "/archives/{Id}",
                async (
                    IMediator mediator, [AsParameters] ForgetBackupArchiveRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    BackupArchiveForgotten => Results.NoContent(),
                    BackupArchiveMissing error => MapArchiveMissing(error),
                    BackupArchiveInUse error => MapArchiveInUse(error),
                    ArchivePlacementConflict error => MapArchivePlacementConflict(error)
                }))
            .WithName("Backups.ForgetBackupArchive")
            .WithAuditActions(BackupAudit.ArchiveForgotten)
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}
