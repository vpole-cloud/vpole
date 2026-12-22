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
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Contracts;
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

public static class DeleteWebServiceDeployment
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapDeleteWebServiceDeploymentEndpoint()
        {
            app.MapDelete(
                    "/{Id}/deployments/{DeploymentId}",
                    async (
                            IMediator mediator, [AsParameters] DeleteWebServiceDeploymentRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            PlacementSummaryDto value => Results.Accepted(value: value),
                            DeleteWebServiceDeploymentError error => MapError(error),
                        }))
                .WithName("DeleteWebServiceDeployment")
                .WithAuditActions(WebServiceAudit.DeploymentRemoved)
                .Produces<PlacementSummaryDto>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record DeleteWebServiceDeploymentRequest(
    [FromRoute] string Id,
    [FromRoute] string DeploymentId,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteWebServiceDeploymentOutcome>, ITenantResourceByIdOperation<WebService>;

public union DeleteWebServiceDeploymentOutcome(PlacementSummaryDto, DeleteWebServiceDeploymentError);

public sealed class DeleteWebServiceDeploymentHandler(
    LoadWebServiceById loadWebService,
    LoadResourceDeploymentSet loadResourceDeploymentSet,
    RequestExactResourceDeploymentDeletion requestExactResourceDeploymentDeletion,
    AdvanceResourceDeploymentRevision advanceResourceDeploymentRevision,
    PersistUpdatedWebServiceOutcome persistWebService,
    PersistCurrentWebServiceRelease persistRelease,
    IQuotaAdmissionExecutor quotaAdmission,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<DeleteWebServiceDeploymentRequest, DeleteWebServiceDeploymentOutcome>
{
    public Task<DeleteWebServiceDeploymentOutcome> HandleAsync(
        DeleteWebServiceDeploymentRequest request,
        CancellationToken cancellationToken = default) => ResourceDeploymentRevisionRetry.RunAsync(
        ct => AttemptAsync(request, ct),
        outcome => outcome.Value is DeleteWebServiceDeploymentError
        {
            Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
        },
        cancellationToken);

    private async Task<DeleteWebServiceDeploymentOutcome> AttemptAsync(
        DeleteWebServiceDeploymentRequest request,
        CancellationToken cancellationToken)
    {
        var webService = await loadWebService(request.TenantId, request.Id, cancellationToken);
        if (webService is null)
            return Error(new DeleteWebServiceDeploymentStateError(new WebServiceNotFound(request.Id)));

        var deployments = await loadResourceDeploymentSet(
            new LoadResourceDeploymentSetRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: request.Id),
            cancellationToken: cancellationToken);
        var current = deployments.SingleOrDefault(deployment => deployment.DeploymentId == request.DeploymentId);
        if (current is null)
            return Error(
                new DeleteWebServiceDeploymentStateError(
                    new WebServiceResourceDeploymentNotFound(request.Id, request.DeploymentId)));
        if (current.DesiredOperation == ResourceDeploymentDesiredOperation.Delete)
            return Error(
                new DeleteWebServiceDeploymentStateError(
                    new WebServiceDeploymentAlreadyDeleting(request.Id, request.DeploymentId)));

        var desiredDeployments = deployments.Where(deployment =>
                deployment.DesiredOperation != ResourceDeploymentDesiredOperation.Delete)
            .ToArray();
        if (desiredDeployments.Length <= 1)
            return Error(
                new DeleteWebServiceDeploymentStateError(new WebServiceLastDeploymentCannotBeRemoved(request.Id)));

        var remaining = desiredDeployments.Where(deployment => deployment.DeploymentId != request.DeploymentId)
            .ToArray();
        var currentQuota = WebServiceDeploymentWorkflow.ToQuotaInput(desiredDeployments, webService.Spec);
        var nextQuota = WebServiceDeploymentWorkflow.ToQuotaInput(remaining, webService.Spec);
        return await quotaAdmission.ExecuteOutcomeAsync<WebServiceQuotaInput, DeleteWebServiceDeploymentOutcome>(
            new ExecuteQuotaAdmissionRequest<WebServiceQuotaInput, DeleteWebServiceDeploymentOutcome>(
                TenantId: webService.TenantId,
                ResourceKey: WebServiceQuotaResourceKey.Create(webService.Id),
                Mutation: new UpdateQuotaMutation<WebServiceQuotaInput>(currentQuota, nextQuota),
                QuotaError: quotaError => Error(quotaError),
                MutationCallback: async (transaction, token) =>
                {
                    var updated = webService.AdvancePlacementDesiredState();
                    var deleted = await requestExactResourceDeploymentDeletion(
                        new ResourceDeploymentExactMutationRequest(
                            webService.TenantId,
                            WebServiceResourceDeployment.ResourceType,
                            webService.Id,
                            current.DeploymentId,
                            current.DeploymentRevision,
                            current.Compute.Profile,
                            ResourceRevision: updated.ActiveRevision),
                        transaction.Session,
                        token);
                    if (deleted is ResourceDeploymentMutationError failure)
                        return transaction.Abort(Error(new DeleteWebServiceDeploymentError(failure)));
                    var result = (PlacementSummaryDto)deleted.Value;

                    var stamped = await advanceResourceDeploymentRevision(
                        new ResourceDeploymentResourceRevisionRequest(
                            webService.TenantId,
                            WebServiceResourceDeployment.ResourceType,
                            webService.Id,
                            updated.ActiveRevision),
                        transaction.Session,
                        token);
                    if (stamped is AdvanceResourceDeploymentRevisionError revisionFailure)
                        return transaction.Abort(Error(new DeleteWebServiceDeploymentError(revisionFailure)));
                    var snapshots = ((MutatedResourceDeployments)stamped.Value).Placements;

                    var retainedSnapshots = snapshots.Where(item =>
                            item.DeploymentId != current.DeploymentId)
                        .ToArray();
                    var eventDeployments = WebServiceDeploymentWorkflow.ToEventDeployments(retainedSnapshots)
                        .AddRange(
                            WebServiceDeploymentWorkflow.ToEventDeployments(
                                [result],
                                WebServiceReleaseDeploymentOperation.Delete))
                        .OrderBy(item => item.ResourceDeploymentId, StringComparer.Ordinal)
                        .ToImmutableList();
                    var saved = await persistWebService(
                        transaction.Session,
                        webService,
                        updated,
                        updated.ToUpdatedEvent(eventDeployments),
                        token);
                    if (saved is WebServiceUpdateConflict persistenceError)
                        return transaction.Abort(Error(new DeleteWebServiceDeploymentError(persistenceError)));
                    if (saved is WebServiceConnectionConflict connectionConflict)
                        return transaction.Abort(Error(new DeleteWebServiceDeploymentError(connectionConflict)));
                    if (saved is WebServiceDependencyUnavailable dependencyUnavailable)
                        return transaction.Abort(Error(new DeleteWebServiceDeploymentError(dependencyUnavailable)));

                    await appendAuditRecord(
                        WebServiceAudit.DeploymentRecord(
                            updated,
                            WebServiceAudit.DeploymentRemoved,
                            WebServiceAudit.User(request.User),
                            result),
                        transaction.Session,
                        token);

                    var releaseDeployments = WebServiceDeploymentWorkflow.ToReleaseDeployments(retainedSnapshots)
                        .AddRange(
                            WebServiceDeploymentWorkflow.ToReleaseDeployments(
                                [result],
                                WebServiceReleaseDeploymentOperation.Delete));
                    var release = WebServiceReleaseFactory.CreatePending(
                        updated.TenantId,
                        updated.Id,
                        updated.ActiveRevision,
                        WebServiceReleaseAction.RemoveDeployment,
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
                    await persistRelease(transaction.Session, release, token);
                    return transaction.Commit(new DeleteWebServiceDeploymentOutcome(result));
                }),
            cancellationToken: cancellationToken);
    }

    private static DeleteWebServiceDeploymentOutcome Error(DeleteWebServiceDeploymentError error) => new(error);
}

public sealed class DeleteWebServiceDeploymentValidator : AbstractValidator<DeleteWebServiceDeploymentRequest>
{
    public DeleteWebServiceDeploymentValidator()
    {
        RuleFor(x => x.Id).MongoObjectId("Web service ID");
        RuleFor(x => x.DeploymentId).MongoObjectId("Resource deployment ID");
    }
}
