// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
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

public static class UpdateWebServiceDeployment
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapUpdateWebServiceDeploymentEndpoint()
        {
            app.MapPut(
                    "/{Id}/deployments/{DeploymentId}",
                    async (
                            IMediator mediator, [AsParameters] UpdateWebServiceDeploymentRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            PlacementSummaryDto value => Results.Accepted(value: value),
                            UpdateWebServiceDeploymentError error => MapError(error),
                        }))
                .WithName("UpdateWebServiceDeployment")
                .WithAuditActions(WebServiceAudit.DeploymentUpdated)
                .Produces<PlacementSummaryDto>(StatusCodes.Status202Accepted);
            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record UpdateWebServiceDeploymentRequest(
    [FromRoute] string Id,
    [FromRoute] string DeploymentId,
    [FromBody] UpdateWebServiceDeploymentBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<UpdateWebServiceDeploymentOutcome>, ITenantResourceByIdOperation<WebService>;

public sealed record UpdateWebServiceDeploymentBody(
    int FixedReplicas,
    string? ComputeProfileId = null
);

public union UpdateWebServiceDeploymentOutcome(PlacementSummaryDto, UpdateWebServiceDeploymentError);

public sealed class UpdateWebServiceDeploymentHandler(
    LoadWebServiceById loadWebService,
    LoadResourceDeploymentSet loadResourceDeploymentSet,
    ResolveComputeProfiles resolveComputeProfiles,
    RequestExactResourceDeploymentApply requestExactResourceDeploymentApply,
    AdvanceResourceDeploymentRevision advanceResourceDeploymentRevision,
    PersistUpdatedWebServiceOutcome persistWebService,
    PersistCurrentWebServiceRelease persistRelease,
    IQuotaAdmissionExecutor quotaAdmission,
    RunMongoOutcomeTransaction<UpdateWebServiceDeploymentOutcome> runMongoTransaction,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<UpdateWebServiceDeploymentRequest, UpdateWebServiceDeploymentOutcome>
{
    public Task<UpdateWebServiceDeploymentOutcome> HandleAsync(
        UpdateWebServiceDeploymentRequest request,
        CancellationToken cancellationToken = default) => ResourceDeploymentRevisionRetry.RunAsync(
        ct => AttemptAsync(request, ct),
        outcome => outcome.Value is UpdateWebServiceDeploymentError
        {
            Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
        },
        cancellationToken);

    private async Task<UpdateWebServiceDeploymentOutcome> AttemptAsync(
        UpdateWebServiceDeploymentRequest request,
        CancellationToken cancellationToken)
    {
        var webService = await loadWebService(request.TenantId, request.Id, cancellationToken);
        if (webService is null)
            return Error(new WebServiceDeploymentMutationStateError(new WebServiceNotFound(request.Id)));

        var deployments = await loadResourceDeploymentSet(
            new LoadResourceDeploymentSetRequest(
                TenantId: request.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: request.Id),
            cancellationToken: cancellationToken);
        var current = deployments.SingleOrDefault(deployment => deployment.DeploymentId == request.DeploymentId);
        if (current is null)
            return Error(
                new WebServiceDeploymentMutationStateError(
                    new WebServiceResourceDeploymentNotFound(request.Id, request.DeploymentId)));

        if (webService.Lifecycle is not ActiveWebServiceLifecycle)
            return Error(new WebServiceDeploymentMutationStateError(new WebServiceUpdateUnavailable(webService.Id)));

        var replacementCompute = await ResolveReplacementComputeAsync(request, current, cancellationToken);
        if (replacementCompute is ComputeProfileResolutionError computeFailure)
            return Error(new UpdateWebServiceDeploymentError(computeFailure));
        var resolution = (ReplacementComputeResolution)replacementCompute.Value;
        var replacement = resolution.Value;

        if (replacement is null && current.FixedReplicas == request.Body.FixedReplicas &&
            WebServiceDeploymentWorkflow.IsDesiredPlacement(current))
            return await runMongoTransaction(
                async (transaction, ct) =>
                {
                    await appendAuditRecord(
                        WebServiceAudit.DeploymentRecord(
                            webService,
                            WebServiceAudit.DeploymentUpdated,
                            WebServiceAudit.User(request.User),
                            current),
                        transaction.Session,
                        ct);
                    return transaction.Commit(new UpdateWebServiceDeploymentOutcome(current));
                },
                cancellationToken);

        var desiredDeployments = deployments.Select(deployment => deployment.DeploymentId == current.DeploymentId
            ? deployment with
            {
                FixedReplicas = request.Body.FixedReplicas,
                Compute = replacement is null ? deployment.Compute : ToComputeSummary(replacement),
            }
            : deployment);
        var currentQuota = WebServiceDeploymentWorkflow.ToQuotaInput(deployments, webService.Spec);
        var nextQuota = WebServiceDeploymentWorkflow.ToQuotaInput(desiredDeployments, webService.Spec);

        return await quotaAdmission.ExecuteOutcomeAsync<WebServiceQuotaInput, UpdateWebServiceDeploymentOutcome>(
            new ExecuteQuotaAdmissionRequest<WebServiceQuotaInput, UpdateWebServiceDeploymentOutcome>(
                TenantId: webService.TenantId,
                ResourceKey: WebServiceQuotaResourceKey.Create(webService.Id),
                Mutation: new UpdateQuotaMutation<WebServiceQuotaInput>(currentQuota, nextQuota),
                QuotaError: quotaError => Error(quotaError),
                MutationCallback: async (transaction, token) =>
                {
                    var updated = webService.AdvancePlacementDesiredState();
                    var result = await requestExactResourceDeploymentApply(
                        WebServiceDeploymentWorkflow.ToExactApplyRequest(
                            webService.TenantId,
                            webService.Id,
                            current,
                            updated.ActiveRevision,
                            replacement,
                            fixedReplicas: request.Body.FixedReplicas),
                        transaction.Session,
                        token);
                    if (result is ResourceDeploymentMutationError failure)
                        return transaction.Abort(Error(new UpdateWebServiceDeploymentError(failure)));
                    var changed = (PlacementSummaryDto)result.Value;

                    var advanced = await advanceResourceDeploymentRevision(
                        new ResourceDeploymentResourceRevisionRequest(
                            webService.TenantId,
                            WebServiceResourceDeployment.ResourceType,
                            webService.Id,
                            updated.ActiveRevision),
                        transaction.Session,
                        token);
                    if (advanced is AdvanceResourceDeploymentRevisionError revisionFailure)
                        return transaction.Abort(Error(new UpdateWebServiceDeploymentError(revisionFailure)));
                    var snapshots = ((MutatedResourceDeployments)advanced.Value).Placements;

                    var saved = await persistWebService(
                        transaction.Session,
                        webService,
                        updated,
                        updated.ToUpdatedEvent(WebServiceDeploymentWorkflow.ToEventDeployments(snapshots)),
                        token);
                    if (saved is WebServiceUpdateConflict persistenceError)
                        return transaction.Abort(Error(new UpdateWebServiceDeploymentError(persistenceError)));
                    if (saved is WebServiceConnectionConflict connectionConflict)
                        return transaction.Abort(Error(new UpdateWebServiceDeploymentError(connectionConflict)));
                    if (saved is WebServiceDependencyUnavailable dependencyUnavailable)
                        return transaction.Abort(Error(new UpdateWebServiceDeploymentError(dependencyUnavailable)));

                    await appendAuditRecord(
                        WebServiceAudit.DeploymentRecord(
                            updated,
                            WebServiceAudit.DeploymentUpdated,
                            WebServiceAudit.User(request.User),
                            changed,
                            WebServiceAudit.PlacementChanges(
                                [WebServiceAudit.Placement(current)],
                                [WebServiceAudit.Placement(changed)])),
                        transaction.Session,
                        token);

                    var release = WebServiceReleaseFactory.CreatePending(
                        updated.TenantId,
                        updated.Id,
                        updated.ActiveRevision,
                        WebServiceReleaseAction.UpdateDeployment,
                        request.User.UserId,
                        request.User.Email,
                        updated.Spec,
                        WebServiceDeploymentWorkflow.ToReleaseDeployments(snapshots),
                        null,
                        null,
                        new WebServiceReleaseFactory.CreateOptions(
                            ObjectId.GenerateNewId().ToString(),
                            timeProvider.GetUtcNow().UtcDateTime),
                        updated.Exposure);
                    await persistRelease(transaction.Session, release, token);
                    return transaction.Commit(new UpdateWebServiceDeploymentOutcome(changed));
                }),
            cancellationToken: cancellationToken);
    }

    private async Task<ReplacementComputeOutcome> ResolveReplacementComputeAsync(
        UpdateWebServiceDeploymentRequest request,
        PlacementSummaryDto current,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Body.ComputeProfileId) || string.Equals(
                request.Body.ComputeProfileId,
                current.Compute.Profile.ComputeProfileId,
                StringComparison.Ordinal))
            return new ReplacementComputeResolution(null);

        var resolved = await resolveComputeProfiles(
            new ComputeProfileBatchResolutionRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                [new ComputeProfileTargetResolutionRequest(current.DeploymentTargetId, request.Body.ComputeProfileId)]),
            cancellationToken);
        return resolved switch
        {
            IReadOnlyList<ResolvedComputeProfile> profiles => new ReplacementComputeResolution(
                profiles.Single().ToResourceDeploymentConfiguration()),
            ComputeProfileResolutionError error => error,
        };
    }

    private static ComputeConfigurationSummaryDto ToComputeSummary(ResourceDeploymentComputeConfiguration compute) =>
        new(
            new ComputeProfileReference(compute.ComputeProfileId),
            compute.DisplayName,
            new ComputeResourceValuesDto(compute.Requests.CpuMillis, compute.Requests.MemoryMi),
            new ComputeResourceValuesDto(compute.Limits.CpuMillis, compute.Limits.MemoryMi),
            []);

    private static UpdateWebServiceDeploymentOutcome Error(UpdateWebServiceDeploymentError error) => new(error);

    private sealed record ReplacementComputeResolution(
        ResourceDeploymentComputeConfiguration? Value
    );

    private union ReplacementComputeOutcome(ReplacementComputeResolution, ComputeProfileResolutionError);
}

public sealed class UpdateWebServiceDeploymentValidator : AbstractValidator<UpdateWebServiceDeploymentRequest>
{
    public UpdateWebServiceDeploymentValidator()
    {
        RuleFor(x => x.Id).MongoObjectId("Web service ID");
        RuleFor(x => x.DeploymentId).MongoObjectId("Resource deployment ID");
        RuleFor(x => x.Body.FixedReplicas).InclusiveBetween(1, 1000);
        RuleFor(x => x.Body.ComputeProfileId)
            .MongoObjectId("Compute profile ID")
            .When(x => !string.IsNullOrWhiteSpace(x.Body.ComputeProfileId));
    }
}
