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
using Pole.Features.Domains.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.Hostnames;

public static class DeleteWebServiceHostname
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapDeleteWebServiceHostnameEndpoint()
        {
            app.MapDelete(
                    "/{Name}/hostnames/{BindingId}",
                    async (
                            IMediator mediator, [AsParameters] DeleteWebServiceHostnameRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            PlacementSummaryDto value => Results.Accepted(value: value),
                            WebServiceHostnameError error => MapError(error),
                        }))
                .WithName("DeleteWebServiceHostname")
                .WithAuditActions(WebServiceAudit.HostnameRemoved)
                .Produces<PlacementSummaryDto>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record DeleteWebServiceHostnameRequest(
    [FromRoute] string Name,
    [FromRoute] string BindingId,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteWebServiceHostnameOutcome>, ITenantResourceByNameOperation<WebService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public union DeleteWebServiceHostnameOutcome(PlacementSummaryDto, WebServiceHostnameError);

internal sealed class DeleteWebServiceHostnameHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadWebServiceById loadWebService,
    LoadResourceDeploymentSet loadPlacements,
    DeleteCustomHostnameBinding deleteCustomHostnameBinding,
    LoadHostnameBindingsForDeploymentInTransaction loadHostnameBindingsForDeploymentInTransaction,
    RequestResourceDeploymentSetApply requestResourceDeploymentSetApply,
    AdvanceResourceDeploymentRevision advanceResourceDeploymentRevision,
    PersistUpdatedWebServiceOutcome persistWebService,
    PersistCurrentWebServiceRelease persistRelease,
    RunMongoOutcomeTransaction<DeleteWebServiceHostnameOutcome> runTransaction,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<DeleteWebServiceHostnameRequest, DeleteWebServiceHostnameOutcome>
{
    public Task<DeleteWebServiceHostnameOutcome> HandleAsync(
        DeleteWebServiceHostnameRequest request,
        CancellationToken cancellationToken = default) => ResourceDeploymentRevisionRetry.RunAsync(
        ct => AttemptAsync(request, ct),
        outcome => outcome.Value is WebServiceHostnameError
        {
            Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
        },
        cancellationToken);

    private async Task<DeleteWebServiceHostnameOutcome> AttemptAsync(
        DeleteWebServiceHostnameRequest request,
        CancellationToken cancellationToken)
    {
        // The authorized ID, not the name: the name may belong to another service by now.
        if (authorizedNames.IdOf(request, actors.Current) is not { } webServiceId ||
            await loadWebService(request.TenantId, webServiceId, cancellationToken) is not { } webService)
            return Error(new WebServiceNameNotFound(request.Name));

        if (webService.Lifecycle is not (ActiveWebServiceLifecycle or AwaitingFirstArtifactWebServiceLifecycle))
            return Error(new WebServiceHostnameAttachmentUnavailable(webService.Id));

        var placements = await loadPlacements(
            new LoadResourceDeploymentSetRequest(
                TenantId: webService.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: webService.Id),
            cancellationToken: cancellationToken);
        if (placements.SingleOrDefault(WebServiceDeploymentWorkflow.IsDesiredPlacement) is not { } placement)
            return Error(
                new WebServiceLifecycleMutationStateError(new WebServiceHasNoActiveDeployments(webService.Id)));

        return await runTransaction(
            (session, ct) => DeleteAndApplySnapshotAsync(request, webService, placement, session, ct),
            cancellationToken);
    }

    private async Task<MongoTransactionDecision<DeleteWebServiceHostnameOutcome>> DeleteAndApplySnapshotAsync(
        DeleteWebServiceHostnameRequest request,
        WebService webService,
        PlacementSummaryDto placement,
        MongoTransactionContext<DeleteWebServiceHostnameOutcome> transaction,
        CancellationToken cancellationToken)
    {
        var bindingsRequest = new LoadHostnameBindingsForDeploymentInTransactionRequest(
            TenantId: request.TenantId,
            ResourceType: WebServiceResourceDeployment.ResourceType,
            ResourceId: webService.Id,
            ResourceDeploymentId: placement.DeploymentId);
        var previousBindings = await loadHostnameBindingsForDeploymentInTransaction(
            bindingsRequest,
            session: transaction.Session,
            cancellationToken: cancellationToken);
        var removedHostname = previousBindings.SingleOrDefault(binding => binding.Id == request.BindingId)?.Hostname;
        var deleted = await deleteCustomHostnameBinding(
            new DeleteCustomHostnameBindingRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                webService.Id,
                placement.DeploymentId,
                request.BindingId),
            transaction.Session,
            cancellationToken);
        if (deleted is CustomHostnameBindingGitOwned owned)
            return Abort(transaction, new WebServiceHostnameError(owned));
        if (deleted is CustomHostnameBindingError deletedError)
            return Abort(transaction, new WebServiceHostnameError(deletedError));

        var currentBindings = await loadHostnameBindingsForDeploymentInTransaction(
            bindingsRequest,
            session: transaction.Session,
            cancellationToken: cancellationToken);
        var updated = webService.AdvancePlacementDesiredState();
        var applied = await requestResourceDeploymentSetApply(
            new ResourceDeploymentSetApplyRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                webService.Id,
                updated.ActiveRevision,
                [
                    new ResourceDeploymentSetApplyItem(
                        placement.DeploymentId,
                        placement.DeploymentRevision,
                        placement.Compute.Profile,
                        new ReplaceIngress(
                            WebServiceDeploymentWorkflow.WithHostnames(
                                placement,
                                currentBindings.Select(binding => binding.Hostname)))),
                ],
                updated.Lifecycle is AwaitingFirstArtifactWebServiceLifecycle
                    ? ResourceDeploymentActivation.KeepPrepared
                    : ResourceDeploymentActivation.Reconcile),
            transaction.Session,
            cancellationToken);
        if (applied is ResourceDeploymentMutationError failure)
            return Abort(transaction, new WebServiceHostnameError(failure));
        var changed = ((MutatedResourceDeployments)applied.Value).Placements.Single(item =>
            item.DeploymentId == placement.DeploymentId);

        var advanced = await advanceResourceDeploymentRevision(
            new ResourceDeploymentResourceRevisionRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                webService.Id,
                updated.ActiveRevision),
            transaction.Session,
            cancellationToken);
        if (advanced is AdvanceResourceDeploymentRevisionError revisionError)
            return Abort(transaction, new WebServiceHostnameError(revisionError));
        var advancedPlacement = ((MutatedResourceDeployments)advanced.Value).Placements.Single();

        var persisted = await persistWebService(
            transaction.Session,
            webService,
            updated,
            updated.ToUpdatedEvent(WebServiceDeploymentWorkflow.ToEventDeployment(advancedPlacement)),
            cancellationToken);
        if (persisted is WebServiceUpdateConflict persistenceError)
            return Abort(transaction, new WebServiceHostnameError(persistenceError));
        if (persisted is WebServiceConnectionConflict connectionConflict)
            return Abort(transaction, new WebServiceHostnameError(connectionConflict));
        if (persisted is WebServiceDependencyUnavailable dependencyUnavailable)
            return Abort(transaction, new WebServiceHostnameError(dependencyUnavailable));

        IReadOnlyList<AuditChange> changes = removedHostname is null
            ? [AuditChange.Named(WebServiceAudit.HostnameField)]
            : [AuditChange.WithValues(WebServiceAudit.HostnameField, removedHostname, null)];
        await appendAuditRecord(
            WebServiceAudit.DeploymentRecord(
                updated,
                WebServiceAudit.HostnameRemoved,
                WebServiceAudit.User(request.User),
                changed,
                changes),
            transaction.Session,
            cancellationToken);

        if (updated.Lifecycle is ActiveWebServiceLifecycle)
        {
            var release = WebServiceReleaseFactory.CreatePending(
                updated.TenantId,
                updated.Id,
                updated.ActiveRevision,
                WebServiceReleaseAction.HostnameChanged,
                request.User.UserId,
                request.User.Email,
                updated.Spec,
                WebServiceDeploymentWorkflow.ToReleaseDeployment(advancedPlacement),
                null,
                null,
                new WebServiceReleaseFactory.CreateOptions(
                    ObjectId.GenerateNewId().ToString(),
                    timeProvider.GetUtcNow().UtcDateTime),
                updated.Exposure,
                changes: WebServiceAudit.ReleaseChanges(changes));
            await persistRelease(transaction.Session, release, cancellationToken);
        }

        return transaction.Commit(new DeleteWebServiceHostnameOutcome(changed));
    }

    private static DeleteWebServiceHostnameOutcome Error(WebServiceHostnameError error) => new(error);

    private static MongoTransactionDecision<DeleteWebServiceHostnameOutcome> Abort(
        MongoTransactionContext<DeleteWebServiceHostnameOutcome> transaction,
        WebServiceHostnameError error) => transaction.Abort(Error(error));
}

public sealed class DeleteWebServiceHostnameValidator : AbstractValidator<DeleteWebServiceHostnameRequest>
{
    public DeleteWebServiceHostnameValidator()
    {
        RuleFor(request => request.Name).NotEmpty();
        RuleFor(request => request.BindingId).MongoObjectId("Hostname binding ID");
    }
}
