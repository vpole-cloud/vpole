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
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Backups.Application.Endpoints.Policies;

[RequiresTenantPermission(BackupsPermissions.Read)]
public sealed record ListBackupPoliciesRequest(
    [FromTenantHeader] string TenantId
) : IMediatorRequest<ListBackupPoliciesOutcome>, ITenantReadScopedOperation;

public union ListBackupPoliciesOutcome(BackupPolicyDto[]);

public sealed class ListBackupPoliciesHandler(
    BackupPolicyQueries reads,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListBackupPoliciesRequest, ListBackupPoliciesOutcome>
{
    public async Task<ListBackupPoliciesOutcome> HandleAsync(
        ListBackupPoliciesRequest request,
        CancellationToken ct = default)
    {
        return await reads.PoliciesAsync(permissions.ReadScopeFor(request), ct);
    }
}

public static class ListBackupPoliciesEndpoint
{
    public static IEndpointRouteBuilder MapListBackupPolicies(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/policies",
                async (
                    IMediator mediator, [AsParameters] ListBackupPoliciesRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    BackupPolicyDto[] value => Results.Ok(value)
                }))
            .WithName("Backups.ListBackupPolicies")
            .Produces<BackupPolicyDto[]>();
        return endpoints;
    }
}
