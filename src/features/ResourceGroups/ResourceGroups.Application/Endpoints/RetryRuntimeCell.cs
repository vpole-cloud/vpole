// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.RuntimeCells;
using Pole.Features.ResourceGroups.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.ResourceGroups.Application.Endpoints;

[RequiresTenantPermission(ResourceGroupsPermissions.Write)]
public sealed record RetryRuntimeCellRequest(
    [FromRoute] string ResourceGroupId,
    [FromRoute] string CellId,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<RetryRuntimeCellOutcome>, ITenantResourceOperation<ResourceGroup>
{
    string ITenantResourceOperation<ResourceGroup>.ResourceId => ResourceGroupId;
}

public union RetryRuntimeCellError(
    RuntimeCellNotFound,
    RuntimeCellRetryRejected,
    ResourceGroupRevisionConflict);

public union RetryRuntimeCellOutcome(RuntimeCellDto, RetryRuntimeCellError);

public sealed class RetryRuntimeCellHandler(
    PersistRuntimeCellRetry persistRuntimeCellRetry
) : IMediatorOutcomeHandler<RetryRuntimeCellRequest, RetryRuntimeCellOutcome>
{
    public async Task<RetryRuntimeCellOutcome> HandleAsync(
        RetryRuntimeCellRequest request,
        CancellationToken cancellationToken = default)
    {
        var retried = await persistRuntimeCellRetry(
            request.TenantId,
            request.ResourceGroupId,
            request.CellId,
            ResourceGroupAudit.User(request.User),
            cancellationToken);
        return retried switch
        {
            RuntimeCell runtimeCell => runtimeCell.ToDto(),
            RuntimeCellNotFound error => new RetryRuntimeCellError(error),
            RuntimeCellRetryRejected error => new RetryRuntimeCellError(error),
            ResourceGroupRevisionConflict error => new RetryRuntimeCellError(error),
        };
    }
}

public sealed class RetryRuntimeCellRequestValidator : AbstractValidator<RetryRuntimeCellRequest>
{
    public RetryRuntimeCellRequestValidator()
    {
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
        RuleFor(request => request.CellId).MongoObjectId("Runtime cell ID");
    }
}

public static class RetryRuntimeCellEndpoint
{
    public static IEndpointRouteBuilder MapRetryRuntimeCellEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{ResourceGroupId}/runtime-cells/{CellId}/retry",
                async (
                    IMediator mediator, [AsParameters] RetryRuntimeCellRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        RuntimeCellDto runtimeCell => Results.Accepted(value: runtimeCell),
                        RetryRuntimeCellError error => ResourceGroupHttpMappings.Map(error),
                    });
                })
            .WithName("RetryRuntimeCell")
            .WithAuditActions(ResourceGroupAudit.RuntimeCellRetried)
            .WithSummary("Requests another attempt for a failed runtime cell.")
            .Produces<RuntimeCellDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
