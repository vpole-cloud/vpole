// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.Deployments;

public static class RetryWebServiceDeployment
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapRetryWebServiceDeploymentEndpoint()
        {
            app.MapPost(
                    "/{Id}/deployments/{DeploymentId}/retry",
                    async (
                            IMediator mediator, [AsParameters] RetryWebServiceDeploymentRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            PlacementSummaryDto value => Results.Accepted(value: value),
                            RetryWebServiceDeploymentError error => MapError(error),
                        }))
                .WithName("RetryWebServiceDeployment")
                .WithAuditActions(WebServiceAudit.DeploymentRetried)
                .Produces<PlacementSummaryDto>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record RetryWebServiceDeploymentRequest(
    [FromRoute] string Id,
    [FromRoute] string DeploymentId,
    [FromBody] RetryWebServiceDeploymentBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<RetryWebServiceDeploymentOutcome>, ITenantOperation;

public sealed record RetryWebServiceDeploymentBody(
    long ExpectedDeploymentRevision,
    string ExpectedOperation
);

public union RetryWebServiceDeploymentOutcome(PlacementSummaryDto, RetryWebServiceDeploymentError);

public sealed class RetryWebServiceDeploymentHandler(
    LoadVisibleWebServiceById loadWebService,
    ITenantPermissionEvaluator permissions,
    LoadExactResourceDeployment loadExactResourceDeployment,
    RetryExactResourceDeployment retryExactResourceDeployment,
    AdvanceResourceDeploymentRevision advanceResourceDeploymentRevision,
    PersistUpdatedWebServiceOutcome persistWebService,
    PersistCurrentWebServiceRelease persistRelease,
    TimeProvider timeProvider,
    RunMongoOutcomeTransaction<RetryWebServiceDeploymentOutcome> runTransaction,
    AppendTenantAuditRecord appendAuditRecord
) : IMediatorOutcomeHandler<RetryWebServiceDeploymentRequest, RetryWebServiceDeploymentOutcome>
{
    public async Task<RetryWebServiceDeploymentOutcome> HandleAsync(
        RetryWebServiceDeploymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var access = await loadWebService.AuthorizeAsync(
            permissions,
            request.Id,
            WebServicesPermissions.Write,
            cancellationToken);
        if (access is WebServiceNotFound notFound)
            return Error(new WebServiceDeploymentMutationStateError(notFound));
        if (access is ResourceGroupPermissionRequired denied)
            return Error(new WebServiceDeploymentMutationStateError(denied));

        var webService = (WebService)access.Value;

        var deployment = await loadExactResourceDeployment(
            new LoadExactResourceDeploymentRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: request.Id,
                DeploymentId: request.DeploymentId),
            cancellationToken: cancellationToken);
        if (deployment is null)
            return Error(
                new WebServiceDeploymentMutationStateError(
                    new WebServiceResourceDeploymentNotFound(request.Id, request.DeploymentId)));

        if (webService.Lifecycle is not ActiveWebServiceLifecycle)
            return Error(new WebServiceDeploymentMutationStateError(new WebServiceUpdateUnavailable(webService.Id)));

        var operation = ParseOperation(request.Body.ExpectedOperation);
        return await runTransaction(
            (transaction, ct) => RetryAsync(request, webService, operation, transaction, ct),
            cancellationToken);
    }

    private async Task<MongoTransactionDecision<RetryWebServiceDeploymentOutcome>> RetryAsync(
        RetryWebServiceDeploymentRequest request,
        WebService webService,
        ResourceDeploymentRequestedOperation operation,
        MongoTransactionContext<RetryWebServiceDeploymentOutcome> transaction,
        CancellationToken cancellationToken)
    {
        var updated = webService.AdvancePlacementDesiredState();
        var retried = await retryExactResourceDeployment(
            new ResourceDeploymentExactRetryRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                request.Id,
                request.DeploymentId,
                request.Body.ExpectedDeploymentRevision,
                operation),
            transaction.Session,
            cancellationToken);
        if (retried is ResourceDeploymentMutationError failure)
            return transaction.Abort(Error(new RetryWebServiceDeploymentError(failure)));

        var stamped = await advanceResourceDeploymentRevision(
            new ResourceDeploymentResourceRevisionRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                request.Id,
                updated.ActiveRevision),
            transaction.Session,
            cancellationToken);
        if (stamped is AdvanceResourceDeploymentRevisionError revisionFailure)
            return transaction.Abort(Error(new RetryWebServiceDeploymentError(revisionFailure)));
        var deployments = ((MutatedResourceDeployments)stamped.Value).Placements;

        var retriedDeployment = deployments.Single(item => item.DeploymentId == request.DeploymentId);
        var retryOperation = operation == ResourceDeploymentRequestedOperation.Delete
            ? WebServiceReleaseDeploymentOperation.Delete
            : WebServiceReleaseDeploymentOperation.Apply;
        var retainedDeployments = deployments.Where(item => item.DeploymentId != request.DeploymentId);
        var eventDeployments = WebServiceDeploymentWorkflow.ToEventDeployments(retainedDeployments)
            .AddRange(WebServiceDeploymentWorkflow.ToEventDeployments([retriedDeployment], retryOperation))
            .OrderBy(item => item.ResourceDeploymentId, StringComparer.Ordinal)
            .ToImmutableList();
        var persisted = await persistWebService(
            transaction.Session,
            webService,
            updated,
            updated.ToUpdatedEvent(eventDeployments),
            cancellationToken);
        if (persisted is WebServiceUpdateConflict persistenceError)
            return transaction.Abort(Error(new RetryWebServiceDeploymentError(persistenceError)));
        if (persisted is WebServiceConnectionConflict connectionConflict)
            return transaction.Abort(Error(new RetryWebServiceDeploymentError(connectionConflict)));
        if (persisted is WebServiceDependencyUnavailable dependencyUnavailable)
            return transaction.Abort(Error(new RetryWebServiceDeploymentError(dependencyUnavailable)));

        await appendAuditRecord(
            WebServiceAudit.DeploymentRecord(
                updated,
                WebServiceAudit.DeploymentRetried,
                WebServiceAudit.User(request.User),
                retriedDeployment),
            transaction.Session,
            cancellationToken);

        var retainedReleaseEntries = WebServiceDeploymentWorkflow.ToReleaseDeployments(retainedDeployments);
        var releaseDeployments = retainedReleaseEntries
            .Concat(WebServiceDeploymentWorkflow.ToReleaseDeployments([retriedDeployment], retryOperation))
            .OrderBy(item => item.ResourceDeploymentId, StringComparer.Ordinal)
            .ToArray();
        var release = WebServiceReleaseFactory.CreatePending(
            updated.TenantId,
            updated.Id,
            updated.ActiveRevision,
            WebServiceReleaseAction.RetryDeployment,
            request.User.UserId,
            request.User.Email,
            updated.Spec,
            releaseDeployments,
            null,
            null,
            new WebServiceReleaseFactory.CreateOptions(
                ObjectId.GenerateNewId().ToString(),
                timeProvider.GetUtcNow().UtcDateTime),
            updated.Exposure);
        await persistRelease(transaction.Session, release, cancellationToken);
        return transaction.Commit(new RetryWebServiceDeploymentOutcome(retriedDeployment));
    }

    private static ResourceDeploymentRequestedOperation ParseOperation(string operation) =>
        string.Equals(operation, "Delete", StringComparison.OrdinalIgnoreCase)
            ? ResourceDeploymentRequestedOperation.Delete
            : ResourceDeploymentRequestedOperation.Apply;

    private static RetryWebServiceDeploymentOutcome Error(RetryWebServiceDeploymentError error) => new(error);
}

public sealed class RetryWebServiceDeploymentValidator : AbstractValidator<RetryWebServiceDeploymentRequest>
{
    public RetryWebServiceDeploymentValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Web service ID");
        RuleFor(request => request.DeploymentId).MongoObjectId("Resource deployment ID");
        RuleFor(request => request.Body.ExpectedDeploymentRevision).GreaterThan(0);
        RuleFor(request => request.Body.ExpectedOperation)
            .Must(value => string.Equals(value, "Apply", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Delete", StringComparison.OrdinalIgnoreCase))
            .WithMessage("Expected operation must be Apply or Delete.");
    }
}
