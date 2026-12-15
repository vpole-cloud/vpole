// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application.Auditing;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.ResourceDeployments.Application.Endpoints;

public sealed record ResourceDeploymentNotFound(
    string DeploymentId
);

public sealed record ResourceDeploymentNotRetryable(
    string DeploymentId
);

public sealed record ResourceDeploymentRetryConflict(
    string DeploymentId
);

public union RetryResourceDeploymentError(
    ResourceDeploymentNotFound,
    ResourceDeploymentNotRetryable,
    ResourceDeploymentRetryConflict);

public union RetryResourceDeploymentOutcome(ResourceDeploymentDto, RetryResourceDeploymentError);

/// <summary>
///     Retries one deployment inside a caller-owned transaction so the state
///     mutation and reconciliation outbox write commit atomically.
/// </summary>
public delegate Task<RetryResourceDeploymentOutcome> RetryResourceDeployment(
    string tenantId,
    string deploymentId,
    long expectedRevision,
    ResourceDeploymentOperation expectedOperation,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

[RequiresTenantPermission(ResourceDeploymentsPermissions.Write)]
public sealed record RetryResourceDeploymentRequest(
    [FromRoute] string DeploymentId,
    [FromTenantHeader] string TenantId,
    CurrentUser User,
    [FromQuery] long? ExpectedRevision = null,
    [FromQuery] string? ExpectedOperation = null
) : IMediatorRequest<RetryResourceDeploymentOutcome>, ITenantResourceOperation<ResourceDeployment>
{
    string ITenantResourceOperation<ResourceDeployment>.ResourceId => DeploymentId;
}

public sealed class RetryResourceDeploymentHandler(
    RunMongoOutcomeTransaction<RetryResourceDeploymentOutcome> runMongoTransaction,
    RetryResourceDeployment retryResourceDeployment,
    LoadResourceRegistrationPlanningSnapshot loadRegistration,
    AppendTenantAuditRecord appendAuditRecord
) : IMediatorOutcomeHandler<RetryResourceDeploymentRequest, RetryResourceDeploymentOutcome>
{
    public Task<RetryResourceDeploymentOutcome> HandleAsync(
        RetryResourceDeploymentRequest request,
        CancellationToken cancellationToken = default) => runMongoTransaction(
        async (transaction, ct) =>
        {
            var operation = Enum.Parse<ResourceDeploymentOperation>(request.ExpectedOperation!);
            var result = await retryResourceDeployment(
                request.TenantId,
                request.DeploymentId,
                request.ExpectedRevision!.Value,
                operation,
                transaction.Session,
                ct);
            return result switch
            {
                ResourceDeploymentDto deployment => transaction.Commit(
                    await RecordAsync(request, deployment, operation, transaction.Session, ct)),
                RetryResourceDeploymentError error => Abort(transaction, error),
            };
        },
        cancellationToken);

    private async Task<ResourceDeploymentDto> RecordAsync(
        RetryResourceDeploymentRequest request,
        ResourceDeploymentDto deployment,
        ResourceDeploymentOperation operation,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var owner = await loadRegistration(
            new LoadRegisteredResourceRequest(
                request.TenantId,
                ResourceTypeId.Create(deployment.ResourceType),
                deployment.ResourceId),
            session,
            ct);
        await appendAuditRecord(
            ResourceDeploymentAudit.RetryRecord(
                request.TenantId,
                deployment,
                owner?.Resource,
                operation switch
                {
                    ResourceDeploymentOperation.Apply => "apply",
                    ResourceDeploymentOperation.Delete => "delete",
                    _ => throw new InvalidOperationException($"Unsupported deployment operation '{operation}'."),
                },
                ResourceDeploymentAudit.User(request.User)),
            session,
            ct);
        return deployment;
    }

    private static MongoTransactionDecision<RetryResourceDeploymentOutcome> Abort(
        MongoTransactionContext<RetryResourceDeploymentOutcome> transaction,
        RetryResourceDeploymentError error) => transaction.Abort(error);
}

public sealed class RetryResourceDeploymentRequestValidator : AbstractValidator<RetryResourceDeploymentRequest>
{
    public RetryResourceDeploymentRequestValidator()
    {
        RuleFor(request => request.DeploymentId).MongoObjectId("Resource deployment ID");
        RuleFor(request => request.ExpectedRevision).NotNull().GreaterThan(0);
        RuleFor(request => request.ExpectedOperation).Must(value => value is "Apply" or "Delete");
    }
}

public static class RetryResourceDeploymentEndpoint
{
    public static IEndpointRouteBuilder MapRetryResourceDeploymentEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{DeploymentId}/retry",
                async (
                    IMediator mediator, [AsParameters] RetryResourceDeploymentRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        ResourceDeploymentDto deployment => Results.Accepted(value: deployment),
                        RetryResourceDeploymentError error => ResourceDeploymentHttpMappings.MapRetryError(error),
                    });
                })
            .WithName("RetryResourceDeployment")
            .WithAuditActions(ResourceDeploymentAudit.Retried)
            .WithSummary("Requests another attempt for a failed resource deployment.")
            .Produces<ResourceDeploymentDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}
