// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.Actors;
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
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.Releases;

public static class RollbackWebService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapRollbackWebServiceEndpoint()
        {
            app.MapPost(
                    "/{Name}/rollback",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] RollbackWebServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            RollbackWebServiceResponse value => Results.Accepted(value: value),
                            RollbackWebServicePublicSpecIncompatible incompatible =>
                                MapRollbackWebServicePublicSpecIncompatible(incompatible),
                            RollbackWebServiceError error => MapError(error),
                        }))
                .WithName("RollbackWebService")
                .WithAuditActions(WebServiceAudit.RolledBack)
                .Produces<RollbackWebServiceResponse>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record RollbackWebServiceRequest(
    [FromRoute] string Name,
    [FromBody] RollbackWebServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<RollbackWebServiceOutcome>, ITenantResourceByNameOperation<WebService>,
    ITenantStoredTargetsOperation
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RollbackWebServiceRequestBody(
    long TargetRevision,
    long? ExpectedRevision = null
);

public sealed record RollbackWebServiceResponse(
    string Id,
    long ResourceRevision,
    string ReleaseId,
    PlacementSummaryDto Placement
);

public sealed record RollbackWebServicePublicSpecIncompatible(
    string WebServiceId,
    long TargetRevision
);

public union RollbackWebServiceOutcome(
    RollbackWebServiceResponse,
    RollbackWebServicePublicSpecIncompatible,
    RollbackWebServiceError);

public sealed class RollbackWebServiceHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadWebServiceById loadWebServiceById,
    LoadSucceededWebServiceRelease loadSucceededWebServiceRelease,
    LoadResourceDeploymentSet loadResourceDeploymentSet,
    RequestResourceDeploymentSetApply requestResourceDeploymentSetApply,
    PersistUpdatedWebServiceOutcome persistUpdatedWebService,
    PersistCurrentWebServiceRelease persistCurrentWebServiceRelease,
    IQuotaAdmissionExecutor quotaAdmissionExecutor,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<RollbackWebServiceRequest, RollbackWebServiceOutcome>
{
    public async Task<RollbackWebServiceOutcome> HandleAsync(
        RollbackWebServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        // The authorized ID, not the name: the name may belong to another service by now.
        if (authorizedNames.IdOf(request, actors.Current) is not { } webServiceId ||
            await loadWebServiceById(request.TenantId, webServiceId, cancellationToken) is not { } webService)
            return Error(new RollbackWebServiceError(new WebServiceNameNotFound(request.Name)));
        if (request.Body.ExpectedRevision != webService.ActiveRevision)
            return Error(new RollbackWebServiceError(new WebServiceUpdateConflict(webService.Id)));
        if (webService.Lifecycle is not ActiveWebServiceLifecycle || webService.Spec.Image is not ImageInfo)
            return Error(new RollbackWebServiceStateError(new WebServiceUpdateUnavailable(webService.Id)));

        var sourceRelease = await loadSucceededWebServiceRelease(
            webService.TenantId,
            webService.Id,
            request.Body.TargetRevision,
            cancellationToken);
        if (sourceRelease is null)
            return Error(
                new RollbackWebServiceStateError(
                    new WebServiceReleaseNotFound(webService.Id, request.Body.TargetRevision)));
        if (sourceRelease.Spec.Image is not ImageInfo)
            return Error(new RollbackWebServiceStateError(new WebServiceUpdateUnavailable(webService.Id)));

        if (sourceRelease.ResourceRevision >= webService.ActiveRevision)
            return Error(
                new RollbackWebServiceStateError(
                    new WebServiceRollbackRevisionNotEligible(webService.Id, request.Body.TargetRevision)));
        if (webService.Exposure.Mode is WebServiceExposureMode.Public &&
            !WebServicePublicIngressPort.Exists(sourceRelease.Spec.Config))
            return new RollbackWebServiceOutcome(
                new RollbackWebServicePublicSpecIncompatible(webService.Id, sourceRelease.ResourceRevision));

        var placements = await loadResourceDeploymentSet(
            new LoadResourceDeploymentSetRequest(
                TenantId: webService.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: webService.Id),
            cancellationToken: cancellationToken);
        if (placements.SingleOrDefault(WebServiceDeploymentWorkflow.IsDesiredPlacement) is not { } placement)
            return Error(new RollbackWebServiceStateError(new WebServiceHasNoActiveDeployments(webService.Id)));

        var currentQuota = WebServiceDeploymentWorkflow.ToQuotaInput(placement, webService.Spec);
        var targetQuota = WebServiceDeploymentWorkflow.ToQuotaInput(placement, sourceRelease.Spec);
        return await quotaAdmissionExecutor.ExecuteOutcomeAsync<WebServiceQuotaInput, RollbackWebServiceOutcome>(
            new ExecuteQuotaAdmissionRequest<WebServiceQuotaInput, RollbackWebServiceOutcome>(
                TenantId: webService.TenantId,
                ResourceKey: WebServiceQuotaResourceKey.Create(webService.Id),
                Mutation: new UpdateQuotaMutation<WebServiceQuotaInput>(currentQuota, targetQuota),
                QuotaError: quotaError => Error(quotaError),
                MutationCallback: async (transaction, ct) =>
                {
                    var updated = webService.Rollback(sourceRelease.Spec);
                    var applied = await requestResourceDeploymentSetApply(
                        new ResourceDeploymentSetApplyRequest(
                            updated.TenantId,
                            WebServiceResourceDeployment.ResourceType,
                            updated.Id,
                            updated.ActiveRevision,
                            [WebServiceDeploymentWorkflow.ToSetApplyItem(placement)]),
                        transaction.Session,
                        ct);
                    if (applied is ResourceDeploymentMutationError applyFailure)
                        return transaction.Abort(Error(new RollbackWebServiceError(applyFailure)));
                    var updatedPlacement = ((MutatedResourceDeployments)applied.Value).Placements.Single();
                    var updatedEvent = updated.ToUpdatedEvent(
                        WebServiceDeploymentWorkflow.ToEventDeployment(updatedPlacement));

                    var persisted = await persistUpdatedWebService(
                        transaction.Session,
                        webService,
                        updated,
                        updatedEvent,
                        ct);
                    if (persisted is WebServiceUpdateConflict persistenceError)
                        return transaction.Abort(Error(new RollbackWebServiceError(persistenceError)));
                    if (persisted is WebServiceConnectionConflict connectionConflict)
                        return transaction.Abort(Error(new RollbackWebServiceError(connectionConflict)));
                    if (persisted is WebServiceDependencyUnavailable dependencyUnavailable)
                        return transaction.Abort(Error(new RollbackWebServiceError(dependencyUnavailable)));

                    var changes = WebServiceAudit.ConfigurationChanges(webService, updated);
                    await appendAuditRecord(
                        WebServiceAudit.Record(
                            updated,
                            WebServiceAudit.RolledBack,
                            WebServiceAudit.User(request.User),
                            changes),
                        transaction.Session,
                        ct);

                    var release = WebServiceReleaseFactory.CreatePending(
                        updated.TenantId,
                        updated.Id,
                        updated.ActiveRevision,
                        WebServiceReleaseAction.Rollback,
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
                        changes: WebServiceAudit.ReleaseChanges(changes));
                    await persistCurrentWebServiceRelease(transaction.Session, release, ct);

                    return transaction.Commit(
                        new RollbackWebServiceOutcome(
                            new RollbackWebServiceResponse(
                                updated.Id,
                                updated.ActiveRevision,
                                release.Id,
                                updatedPlacement)));
                }),
            cancellationToken: cancellationToken);
    }

    private static RollbackWebServiceOutcome Error(RollbackWebServiceError error) => new(error);
}

public sealed class RollbackWebServiceValidator : AbstractValidator<RollbackWebServiceRequest>
{
    public RollbackWebServiceValidator()
    {
        RuleFor(request => request.Body.TargetRevision).GreaterThan(0);
        RuleFor(request => request.Body.ExpectedRevision).NotNull().GreaterThan(0);
    }
}
