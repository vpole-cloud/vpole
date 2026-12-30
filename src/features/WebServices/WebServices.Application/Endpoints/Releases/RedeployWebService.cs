// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.Actors;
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
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.Releases;

public static class RedeployWebService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapRedeployWebServiceEndpoint()
        {
            app.MapPost(
                    "/{Name}/redeploy",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] RedeployWebServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            RedeployWebServiceResponse value => Results.Accepted(value: value),
                            RedeployWebServiceError error => MapError(error),
                        }))
                .WithName("RedeployWebService")
                .WithAuditActions(WebServiceAudit.Redeployed)
                .Produces<RedeployWebServiceResponse>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record RedeployWebServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    CurrentUser User,
    [FromQuery] long? ExpectedRevision = null
) : IMediatorRequest<RedeployWebServiceOutcome>, ITenantResourceByNameOperation<WebService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed record RedeployWebServiceResponse(
    string Id,
    long ResourceRevision,
    string ReleaseId,
    PlacementSummaryDto Placement
);

public union RedeployWebServiceOutcome(RedeployWebServiceResponse, RedeployWebServiceError);

public sealed class RedeployWebServiceHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadWebServiceById loadWebServiceById,
    LoadResourceDeploymentSet loadResourceDeploymentSet,
    RequestResourceDeploymentSetApply requestResourceDeploymentSetApply,
    PersistUpdatedWebServiceOutcome persistUpdatedWebService,
    PersistCurrentWebServiceRelease persistCurrentWebServiceRelease,
    RunMongoOutcomeTransaction<RedeployWebServiceOutcome> runMongoTransaction,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<RedeployWebServiceRequest, RedeployWebServiceOutcome>
{
    public async Task<RedeployWebServiceOutcome> HandleAsync(
        RedeployWebServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        // The authorized ID, not the name: the name may belong to another service by now.
        if (authorizedNames.IdOf(request, actors.Current) is not { } webServiceId ||
            await loadWebServiceById(request.TenantId, webServiceId, cancellationToken) is not { } webService)
            return Error(new RedeployWebServiceError(new WebServiceNameNotFound(request.Name)));
        if (request.ExpectedRevision != webService.ActiveRevision)
            return Error(new RedeployWebServiceError(new WebServiceUpdateConflict(webService.Id)));
        if (webService.Lifecycle is not ActiveWebServiceLifecycle)
            return Error(new WebServiceLifecycleMutationStateError(new WebServiceUpdateUnavailable(webService.Id)));

        var placements = await loadResourceDeploymentSet(
            new LoadResourceDeploymentSetRequest(
                TenantId: webService.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: webService.Id),
            cancellationToken: cancellationToken);
        if (placements.SingleOrDefault(WebServiceDeploymentWorkflow.IsDesiredPlacement) is not { } placement)
            return Error(
                new WebServiceLifecycleMutationStateError(new WebServiceHasNoActiveDeployments(webService.Id)));

        return await runMongoTransaction(
            async (transaction, ct) =>
            {
                var updated = webService.Redeploy();
                var deploymentsResult = await requestResourceDeploymentSetApply(
                    new ResourceDeploymentSetApplyRequest(
                        webService.TenantId,
                        WebServiceResourceDeployment.ResourceType,
                        webService.Id,
                        updated.ActiveRevision,
                        [WebServiceDeploymentWorkflow.ToSetApplyItem(placement)]),
                    transaction.Session,
                    ct);
                if (deploymentsResult is ResourceDeploymentMutationError deploymentsFailure)
                    return transaction.Abort(Error(new RedeployWebServiceError(deploymentsFailure)));
                var updatedPlacement = ((MutatedResourceDeployments)deploymentsResult.Value).Placements.Single();
                var updatedEvent
                    = updated.ToUpdatedEvent(WebServiceDeploymentWorkflow.ToEventDeployment(updatedPlacement));

                var persisted = await persistUpdatedWebService(
                    transaction.Session,
                    webService,
                    updated,
                    updatedEvent,
                    ct);
                if (persisted is WebServiceUpdateConflict persistenceError)
                    return transaction.Abort(Error(new RedeployWebServiceError(persistenceError)));
                if (persisted is WebServiceConnectionConflict connectionConflict)
                    return transaction.Abort(Error(new RedeployWebServiceError(connectionConflict)));
                if (persisted is WebServiceDependencyUnavailable dependencyUnavailable)
                    return transaction.Abort(Error(new RedeployWebServiceError(dependencyUnavailable)));

                await appendAuditRecord(
                    WebServiceAudit.Record(updated, WebServiceAudit.Redeployed, WebServiceAudit.User(request.User)),
                    transaction.Session,
                    ct);

                var release = WebServiceReleaseFactory.CreatePending(
                    updated.TenantId,
                    updated.Id,
                    updated.ActiveRevision,
                    WebServiceReleaseAction.Redeploy,
                    request.User.UserId,
                    request.User.Email,
                    updated.Spec,
                    WebServiceDeploymentWorkflow.ToReleaseDeployment(updatedPlacement),
                    traceId: updatedEvent.EventCore.TraceId,
                    correlationId: updatedEvent.EventCore.CorrelationId,
                    new WebServiceReleaseFactory.CreateOptions(
                        ObjectId.GenerateNewId().ToString(),
                        timeProvider.GetUtcNow().UtcDateTime),
                    updated.Exposure,
                    changes: []);
                await persistCurrentWebServiceRelease(transaction.Session, release, ct);

                return transaction.Commit(
                    new RedeployWebServiceOutcome(
                        new RedeployWebServiceResponse(
                            updated.Id,
                            updated.ActiveRevision,
                            release.Id,
                            updatedPlacement)));
            },
            cancellationToken);
    }

    private static RedeployWebServiceOutcome Error(RedeployWebServiceError error) => new(error);
}

public sealed class RedeployWebServiceValidator : AbstractValidator<RedeployWebServiceRequest>
{
    public RedeployWebServiceValidator()
    {
        RuleFor(request => request.ExpectedRevision).NotNull().GreaterThan(0);
    }
}
