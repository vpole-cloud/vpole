// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

using Pole.Features.ResourceDeployments.Contracts;

public sealed record ListSeaweedFSOutcome(
    IReadOnlyList<SeaweedFSServiceDto> Items,
    long TotalCount,
    int PageNumber,
    int PageSize
);

[RequiresTenantPermission(SeaweedFSPermissions.Read)]
public sealed record ListSeaweedFSRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] string? Search = null,
    [FromQuery] string? ResourceGroupId = null,
    [FromQuery] int PageNumber = 1,
    [FromQuery] int PageSize = 20
) : IMediatorRequest<ListSeaweedFSOutcome>, ITenantReadScopedOperation;

public sealed class ListSeaweedFSValidator : AbstractValidator<ListSeaweedFSRequest>
{
    public ListSeaweedFSValidator()
    {
        RuleFor(x => x.Search).MaximumLength(100);
        RuleFor(x => x.PageNumber).InclusiveBetween(1, 1000000);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100);
        RuleFor(x => x.ResourceGroupId).OptionalMongoObjectId("Resource group ID");
    }
}

public sealed class ListSeaweedFSHandler(
    SeaweedFSQueries query,
    LoadResourceDeployments deployments,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListSeaweedFSRequest, ListSeaweedFSOutcome>
{
    public async Task<ListSeaweedFSOutcome> HandleAsync(
        ListSeaweedFSRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = await query.PageAsync(
            permissions.ReadScopeFor(request).Narrow(request.ResourceGroupId),
            request.Search,
            request.PageNumber,
            request.PageSize,
            cancellationToken);
        var ids = page.Items.Select(x => x.Id).ToArray();
        var placement = await deployments(
            new(request.TenantId, SeaweedFSResourceDeployment.ResourceType, ids),
            cancellationToken);
        var statuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(request.TenantId, SeaweedFSResourceDeployment.GitOpsKind, ids),
            cancellationToken);
        return new ListSeaweedFSOutcome(
            page.Items
                .Select(x => x.ToDto(placement.GetValueOrDefault(x.Id)) with
                {
                    GitOps = statuses.GetValueOrDefault(x.Id),
                })
                .ToArray(),
            page.Count,
            request.PageNumber,
            request.PageSize);
    }
}

public static class ListSeaweedFSEndpoint
{
    public static IEndpointRouteBuilder MapListSeaweedFSEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    IMediator mediator, [AsParameters] ListSeaweedFSRequest request,
                    CancellationToken ct) =>
                (await mediator.Send(request, ct)).ToHttpResult(value => Results.Ok(value)))
            .WithName("ListSeaweedFS")
            .Produces<ListSeaweedFSOutcome>();
        return app;
    }
}
