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
using Pole.Dns;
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
using Pole.Workloads;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints.Hostnames;

public static class AddWebServiceHostname
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapAddWebServiceHostnameEndpoint()
        {
            app.MapPost(
                    "/{Name}/hostnames",
                    async (
                            IMediator mediator, [AsParameters] AddWebServiceHostnameRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            PlacementSummaryDto value => Results.Accepted(value: value),
                            WebServiceHostnameError error => MapError(error),
                        }))
                .WithName("AddWebServiceHostname")
                .WithAuditActions(WebServiceAudit.HostnameAdded)
                .Produces<PlacementSummaryDto>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record AddWebServiceHostnameRequest(
    [FromRoute] string Name,
    [FromBody] AddWebServiceHostnameBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<AddWebServiceHostnameOutcome>, ITenantResourceByNameOperation<WebService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed record AddWebServiceHostnameBody(
    string TenantDomainZoneId,
    string RelativeName,
    string TechnicalName
);

public union AddWebServiceHostnameOutcome(PlacementSummaryDto, WebServiceHostnameError);

internal sealed class AddWebServiceHostnameHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadWebServiceById loadWebService,
    LoadResourceDeploymentSet loadPlacements,
    CreateCustomHostnameBinding createCustomHostnameBinding,
    LoadHostnameBindingsForDeploymentInTransaction loadHostnameBindingsForDeploymentInTransaction,
    RequestResourceDeploymentSetApply requestResourceDeploymentSetApply,
    AdvanceResourceDeploymentRevision advanceResourceDeploymentRevision,
    PersistUpdatedWebServiceOutcome persistWebService,
    PersistCurrentWebServiceRelease persistRelease,
    RunMongoOutcomeTransaction<AddWebServiceHostnameOutcome> runTransaction,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<AddWebServiceHostnameRequest, AddWebServiceHostnameOutcome>
{
    public Task<AddWebServiceHostnameOutcome> HandleAsync(
        AddWebServiceHostnameRequest request,
        CancellationToken cancellationToken = default) => ResourceDeploymentRevisionRetry.RunAsync(
        ct => AttemptAsync(request, ct),
        outcome => outcome.Value is WebServiceHostnameError
        {
            Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
        },
        cancellationToken);

    private async Task<AddWebServiceHostnameOutcome> AttemptAsync(
        AddWebServiceHostnameRequest request,
        CancellationToken cancellationToken)
    {
        // The authorized ID, not the name: the name may belong to another service by now.
        if (authorizedNames.IdOf(request, actors.Current) is not { } webServiceId ||
            await loadWebService(request.TenantId, webServiceId, cancellationToken) is not { } webService)
            return Error(new WebServiceNameNotFound(request.Name));
        if (webService.Exposure.Mode is WebServiceExposureMode.Private ||
            webService.Lifecycle is not (ActiveWebServiceLifecycle or AwaitingFirstArtifactWebServiceLifecycle))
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
            (transaction, ct) => CreateAndApplySnapshotAsync(request, webService, placement, transaction, ct),
            cancellationToken);
    }

    private async Task<MongoTransactionDecision<AddWebServiceHostnameOutcome>> CreateAndApplySnapshotAsync(
        AddWebServiceHostnameRequest request,
        WebService webService,
        PlacementSummaryDto placement,
        MongoTransactionContext<AddWebServiceHostnameOutcome> transaction,
        CancellationToken cancellationToken)
    {
        var created = await createCustomHostnameBinding(
            new CreateCustomHostnameBindingRequest(
                ObjectId.GenerateNewId().ToString(),
                request.TenantId,
                request.Body.TenantDomainZoneId,
                placement.DeploymentTargetId,
                WebServiceResourceDeployment.ResourceType,
                webService.Id,
                placement.DeploymentId,
                request.Body.RelativeName,
                request.Body.TechnicalName),
            transaction.Session,
            cancellationToken);
        if (created is CustomHostnameBindingError createdError)
            return Abort(transaction, new WebServiceHostnameError(createdError));

        var hostname = ((HostnameBindingSnapshot)created.Value).Hostname;
        return await ApplyBindingSnapshotAsync(
            request,
            webService,
            placement,
            hostname,
            transaction,
            cancellationToken);
    }

    private async Task<MongoTransactionDecision<AddWebServiceHostnameOutcome>> ApplyBindingSnapshotAsync(
        AddWebServiceHostnameRequest request,
        WebService webService,
        PlacementSummaryDto placement,
        string hostname,
        MongoTransactionContext<AddWebServiceHostnameOutcome> transaction,
        CancellationToken cancellationToken)
    {
        var snapshots = await loadHostnameBindingsForDeploymentInTransaction(
            new LoadHostnameBindingsForDeploymentInTransactionRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: webService.Id,
                ResourceDeploymentId: placement.DeploymentId),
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
                                snapshots.Select(binding => binding.Hostname)))),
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

        IReadOnlyList<AuditChange> changes = [AuditChange.WithValues(WebServiceAudit.HostnameField, null, hostname)];
        await appendAuditRecord(
            WebServiceAudit.DeploymentRecord(
                updated,
                WebServiceAudit.HostnameAdded,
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

        return transaction.Commit(new AddWebServiceHostnameOutcome(changed));
    }

    private static AddWebServiceHostnameOutcome Error(WebServiceHostnameError error) => new(error);

    private static MongoTransactionDecision<AddWebServiceHostnameOutcome> Abort(
        MongoTransactionContext<AddWebServiceHostnameOutcome> transaction,
        WebServiceHostnameError error) => transaction.Abort(Error(error));
}

public sealed class AddWebServiceHostnameValidator : AbstractValidator<AddWebServiceHostnameRequest>
{
    public AddWebServiceHostnameValidator()
    {
        RuleFor(request => request.Name).NotEmpty();
        RuleFor(request => request.Body.TenantDomainZoneId).MongoObjectId("Domain zone ID");
        RuleFor(request => request.Body.TechnicalName).NotEmpty().Must(ResourceTechnicalName.IsValid);
        RuleFor(request => request.Body.RelativeName).NotEmpty().MaximumLength(253).Must(IsValidRelativeName);
    }

    private static bool IsValidRelativeName(string value)
    {
        try
        {
            RelativeDnsName.Create(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
