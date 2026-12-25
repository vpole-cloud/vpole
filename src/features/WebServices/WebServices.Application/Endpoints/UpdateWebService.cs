// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Database;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Contracts;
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

namespace Pole.Features.WebServices.Application.Endpoints;

public static class UpdateWebService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapUpdateWebServiceEndpoint()
        {
            app.MapPut(
                    "/{Id}",
                    async (
                        IMediator mediator, [AsParameters] UpdateWebServiceRequest request,
                        CancellationToken cancellationToken) =>
                    {
                        var result = await mediator.Send(request, cancellationToken);
                        return result.ToHttpResult(outcome => outcome switch
                        {
                            UpdateWebServiceResponse value => Results.Accepted(value: value),
                            UpdateWebServiceError error => MapError(error),
                        });
                    })
                .WithName("UpdateWebService")
                .WithAuditActions(WebServiceAudit.Updated)
                .Produces<UpdateWebServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record UpdateWebServiceRequest(
    [FromRoute] string Id,
    [FromBody] UpdateWebServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<UpdateWebServiceOutcome>, ITenantResourceByIdOperation<WebService>, ITenantStoredTargetsOperation;

public sealed record UpdateWebServiceRequestBody(
    WebServiceSpecDto Spec,
    ImmutableHashSet<string> Tags,
    [property: JsonConverter(typeof(WebServiceExposureModeJsonConverter))]
    WebServiceExposureMode Exposure,
    int Replicas,
    string? ComputeProfileId = null,
    long? ExpectedRevision = null
);

public sealed record UpdateWebServiceResponse(
    string Id,
    long ResourceRevision,
    PlacementSummaryDto Placement
);

public union UpdateWebServiceOutcome(UpdateWebServiceResponse, UpdateWebServiceError);

public sealed class UpdateWebServiceHandler(
    LoadWebServiceById loadWebServiceById,
    LoadResourceDeploymentSet loadResourceDeploymentSet,
    ResolveComputeProfile resolveComputeProfile,
    AdmitDeploymentTargetPublicIngressForNewWorkload admitPublicIngress,
    GetOrCreateGeneratedDomainZones getOrCreateGeneratedDomainZones,
    CreateGeneratedHostnameBindings createGeneratedHostnameBindings,
    LoadHostnameBindingsForDeploymentInTransaction loadHostnameBindingsForDeployment,
    RequestResourceDeploymentSetApply requestResourceDeploymentSetApply,
    AdvanceResourceDeploymentRevision advanceResourceDeploymentRevision,
    PersistUpdatedWebServiceOutcome persistUpdatedWebService,
    PersistCurrentWebServiceRelease persistCurrentWebServiceRelease,
    AppendTenantAuditRecord appendAuditRecord,
    IQuotaAdmissionExecutor quotaAdmissionExecutor,
    RunMongoOutcomeTransaction<UpdateWebServiceOutcome> runMongoTransaction,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<UpdateWebServiceRequest, UpdateWebServiceOutcome>
{
    public Task<UpdateWebServiceOutcome> HandleAsync(
        UpdateWebServiceRequest request,
        CancellationToken cancellationToken = default) => ResourceDeploymentRevisionRetry.RunAsync(
        ct => AttemptAsync(request, ct),
        outcome => outcome.Value is UpdateWebServiceError
        {
            Value: ResourceDeploymentMutationError { Value: ResourceDeploymentChanged },
        },
        cancellationToken);

    private async Task<UpdateWebServiceOutcome> AttemptAsync(
        UpdateWebServiceRequest request,
        CancellationToken cancellationToken)
    {
        var webService = await loadWebServiceById(request.TenantId, request.Id, cancellationToken);
        if (webService is null)
            return Error(new WebServiceLifecycleMutationStateError(new WebServiceNotFound(request.Id)));
        if (request.Body.ExpectedRevision is not null && request.Body.ExpectedRevision != webService.ActiveRevision)
            return Error(new UpdateWebServiceError(new WebServiceUpdateConflict(webService.Id)));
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

        var nextSpec = request.Body.Spec.ToDomain();
        if (nextSpec.Image is not ImageInfo requestedImage)
            return Error(new WebServiceLifecycleMutationStateError(new WebServiceUpdateUnavailable(webService.Id)));

        if (webService.Spec.Image is DeliveredSourceBuildImage delivered)
        {
            if (requestedImage.Server != delivered.Image.Server || requestedImage.Name != delivered.Image.Name ||
                requestedImage.Tag != delivered.Image.Tag)
                return Error(new WebServiceLifecycleMutationStateError(new WebServiceUpdateUnavailable(webService.Id)));

            nextSpec = nextSpec with { Image = delivered };
        }
        else if (webService.Spec.Image is ImageInfo currentImage && requestedImage.Server == currentImage.Server &&
                 requestedImage.Name == currentImage.Name)
        {
            // The owner retains registry authorization when the repository identity is unchanged.
            nextSpec = nextSpec with { Image = requestedImage with { SecretName = currentImage.SecretName } };
        }

        var nextExposure = WebServiceExposure.Create(
            request.Body.Exposure,
            webService.Exposure.GeneratedHostnameLabelPrefix);
        var nextWebService = webService.UpdateDesiredState(nextSpec, request.Body.Tags, nextExposure);
        DeploymentTargetPublicIngressDto? publicTarget = null;
        if (webService.Exposure.Mode is WebServiceExposureMode.Private &&
            nextExposure.Mode is WebServiceExposureMode.Public)
        {
            var targetResult = await admitPublicIngress(
                new DeploymentTargetAdmissionRequest(
                    webService.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    webService.IsolationScopeId,
                    placement.DeploymentTargetId,
                    DeploymentTargetRequiredCapabilities.PublicIngress),
                cancellationToken);
            if (targetResult is not DeploymentTargetPublicIngressDto admitted)
                return Error(new UpdateWebServiceError(ToAdmissionError(targetResult)));
            publicTarget = admitted;
        }

        var computeResult = await ResolveReplacementComputeAsync(request, placement, cancellationToken);
        if (computeResult is ComputeProfileResolutionError computeError)
            return Error(new UpdateWebServiceError(computeError));
        var replacementCompute = ((ReplacementCompute)computeResult.Value).Value;
        var nextReplicas = request.Body.Replicas;
        var placementChanges = replacementCompute is not null || nextReplicas != placement.FixedReplicas;
        if (placementChanges && Equals(nextWebService, webService))
            nextWebService = webService.AdvancePlacementDesiredState();

        if (Equals(nextWebService, webService))
            return await runMongoTransaction(
                async (transaction, ct) =>
                {
                    await appendAuditRecord(
                        WebServiceAudit.Record(
                            webService,
                            WebServiceAudit.Updated,
                            WebServiceAudit.User(request.User)),
                        transaction.Session,
                        ct);
                    return transaction.Commit(
                        new UpdateWebServiceOutcome(
                            new UpdateWebServiceResponse(webService.Id, webService.ActiveRevision, placement)));
                },
                cancellationToken);

        var nextRequests = replacementCompute?.Requests;
        var nextPlacement = placement with
        {
            FixedReplicas = nextReplicas,
            Compute = nextRequests is null
                ? placement.Compute
                : placement.Compute with
                {
                    Requests = new ComputeResourceValuesDto(nextRequests.CpuMillis, nextRequests.MemoryMi),
                },
        };
        var currentQuota = WebServiceDeploymentWorkflow.ToQuotaInput([placement], webService.Spec);
        var nextQuota = WebServiceDeploymentWorkflow.ToQuotaInput([nextPlacement], nextSpec);
        return await quotaAdmissionExecutor.ExecuteOutcomeAsync<WebServiceQuotaInput, UpdateWebServiceOutcome>(
            new ExecuteQuotaAdmissionRequest<WebServiceQuotaInput, UpdateWebServiceOutcome>(
                TenantId: webService.TenantId,
                ResourceKey: WebServiceQuotaResourceKey.Create(webService.Id),
                Mutation: new UpdateQuotaMutation<WebServiceQuotaInput>(currentQuota, nextQuota),
                QuotaError: quotaError => Error(quotaError),
                MutationCallback: async (transaction, ct) =>
                {
                    var physicalChanges = placementChanges || !webService.Spec.HasSameConfiguration(nextSpec) ||
                        webService.Exposure.Mode != nextWebService.Exposure.Mode;
                    IReadOnlyList<PlacementSummaryDto> updatedPlacements;
                    if (physicalChanges)
                    {
                        var ingressResult = await ResolveIngressChangeAsync(
                            transaction.Session,
                            webService,
                            nextWebService,
                            placement,
                            publicTarget,
                            ct);
                        if (ingressResult is GeneratedDomainZoneError zonesError)
                            return transaction.Abort(Error(new UpdateWebServiceError(zonesError)));
                        if (ingressResult is GeneratedHostnameBindingError bindingsError)
                            return transaction.Abort(Error(new UpdateWebServiceError(bindingsError)));
                        var deploymentsResult = await requestResourceDeploymentSetApply(
                            new ResourceDeploymentSetApplyRequest(
                                webService.TenantId,
                                WebServiceResourceDeployment.ResourceType,
                                webService.Id,
                                nextWebService.ActiveRevision,
                                [
                                    new ResourceDeploymentSetApplyItem(
                                        placement.DeploymentId,
                                        placement.DeploymentRevision,
                                        placement.Compute.Profile,
                                        (ResourceDeploymentIngressChange)ingressResult.Value,
                                        replacementCompute,
                                        nextReplicas),
                                ]),
                            transaction.Session,
                            ct);
                        if (deploymentsResult is ResourceDeploymentMutationError deploymentError)
                            return transaction.Abort(Error(new UpdateWebServiceError(deploymentError)));
                        updatedPlacements = ((MutatedResourceDeployments)deploymentsResult.Value).Placements;
                    }
                    else
                    {
                        var deploymentsResult = await advanceResourceDeploymentRevision(
                            new ResourceDeploymentResourceRevisionRequest(
                                webService.TenantId,
                                WebServiceResourceDeployment.ResourceType,
                                webService.Id,
                                nextWebService.ActiveRevision),
                            transaction.Session,
                            ct);
                        if (deploymentsResult is AdvanceResourceDeploymentRevisionError revisionError)
                            return transaction.Abort(Error(new UpdateWebServiceError(revisionError)));
                        updatedPlacements = ((MutatedResourceDeployments)deploymentsResult.Value).Placements;
                    }

                    var updatedPlacement = updatedPlacements.Single(WebServiceDeploymentWorkflow.IsDesiredPlacement);
                    var persisted = await persistUpdatedWebService(
                        transaction.Session,
                        webService,
                        nextWebService,
                        nextWebService.ToUpdatedEvent(
                            WebServiceDeploymentWorkflow.ToEventDeployments([updatedPlacement])),
                        ct);
                    if (persisted is WebServiceUpdateConflict persistenceError)
                        return transaction.Abort(Error(new UpdateWebServiceError(persistenceError)));
                    if (persisted is WebServiceConnectionConflict connectionConflict)
                        return transaction.Abort(Error(new UpdateWebServiceError(connectionConflict)));
                    if (persisted is WebServiceDependencyUnavailable dependencyUnavailable)
                        return transaction.Abort(Error(new UpdateWebServiceError(dependencyUnavailable)));

                    await appendAuditRecord(
                        WebServiceAudit.Record(
                            nextWebService,
                            WebServiceAudit.Updated,
                            WebServiceAudit.User(request.User),
                            [
                                .. WebServiceAudit.ConfigurationChanges(webService, nextWebService),
                                .. WebServiceAudit.PlacementChanges(
                                    [WebServiceAudit.Placement(placement)],
                                    [WebServiceAudit.Placement(updatedPlacement)]),
                            ]),
                        transaction.Session,
                        ct);

                    var release = WebServiceReleaseFactory.CreatePending(
                        nextWebService.TenantId,
                        nextWebService.Id,
                        nextWebService.ActiveRevision,
                        WebServiceReleaseAction.Update,
                        request.User.UserId,
                        request.User.Email,
                        nextWebService.Spec,
                        WebServiceDeploymentWorkflow.ToReleaseDeployments([updatedPlacement]),
                        traceId: null,
                        correlationId: null,
                        new WebServiceReleaseFactory.CreateOptions(
                            ObjectId.GenerateNewId().ToString(),
                            timeProvider.GetUtcNow().UtcDateTime),
                        exposure: nextWebService.Exposure);
                    await persistCurrentWebServiceRelease(transaction.Session, release, ct);

                    return transaction.Commit(
                        new UpdateWebServiceOutcome(
                            new UpdateWebServiceResponse(
                                nextWebService.Id,
                                nextWebService.ActiveRevision,
                                updatedPlacement)));
                }),
            cancellationToken: cancellationToken);
    }

    private static DeploymentTargetPublicIngressAdmissionError ToAdmissionError(
        DeploymentTargetPublicIngressAdmissionResult outcome) => outcome switch
    {
        DeploymentTargetPublicIngressDto => throw new InvalidOperationException(
            "Public ingress admission returned an inconsistent result."),
        DeploymentTargetNotFound error => error,
        DeploymentTargetDisabled error => error,
        DeploymentTargetDeletionRequested error => error,
        DeploymentTargetNewWorkloadsDisabled error => error,
        NoDeploymentTargetAcceptsPublicWorkloads error => error,
        DeploymentTargetSelectionRequired error => error,
        DeploymentTargetPublicIngressUnavailable error => error,
    };

    /// <summary>The current profile keeps its snapshot, also when the catalog changed since.</summary>
    private async Task<ReplacementComputeOutcome> ResolveReplacementComputeAsync(
        UpdateWebServiceRequest request,
        PlacementSummaryDto placement,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Body.ComputeProfileId) ||
            request.Body.ComputeProfileId == placement.Compute.Profile.ComputeProfileId)
            return new ReplacementCompute(null);

        var resolved = await resolveComputeProfile(
            new ComputeProfileResolutionRequest(
                request.Body.ComputeProfileId,
                placement.DeploymentTargetId,
                request.TenantId,
                WebServiceResourceDeployment.ResourceType),
            cancellationToken);
        return resolved switch
        {
            ResolvedComputeProfile profile => new ReplacementCompute(profile.ToResourceDeploymentConfiguration()),
            ComputeProfileResolutionError error => error,
        };
    }

    private async Task<IngressChangeOutcome> ResolveIngressChangeAsync(
        IClientSessionHandle session,
        WebService current,
        WebService updated,
        PlacementSummaryDto placement,
        DeploymentTargetPublicIngressDto? publicTarget,
        CancellationToken cancellationToken)
    {
        if (current.Exposure.Mode is WebServiceExposureMode.Public &&
            updated.Exposure.Mode is WebServiceExposureMode.Private)
            return new ClearIngress();
        if (publicTarget is null)
            return new PreserveIngress();

        var zonesResult = await getOrCreateGeneratedDomainZones(
            [
                new GetOrCreateGeneratedZoneRequest(
                    updated.TenantId,
                    publicTarget.DeploymentTargetId,
                    publicTarget.PublicBaseDomain,
                    publicTarget.WorkloadConfigurationRevision),
            ],
            session,
            cancellationToken);
        if (zonesResult is GeneratedDomainZoneError zonesError)
            return zonesError;

        // A service that was public before still has its generated hostname until the private apply succeeds.
        var existingBindings = await loadHostnameBindingsForDeployment(
            new LoadHostnameBindingsForDeploymentInTransactionRequest(
                TenantId: updated.TenantId,
                ResourceType: WebServiceResourceDeployment.ResourceType,
                ResourceId: updated.Id,
                ResourceDeploymentId: placement.DeploymentId),
            session: session,
            cancellationToken: cancellationToken);
        var generated = existingBindings.SingleOrDefault(binding => binding.Kind == HostnameBindingKinds.Generated);
        if (generated is null)
        {
            var zone = ((IReadOnlyList<TenantDomainZoneSnapshot>)zonesResult.Value).Single();
            var bindingsResult = await createGeneratedHostnameBindings(
                [
                    new CreateGeneratedHostnameBindingRequest(
                        updated.TenantId,
                        zone.Id,
                        placement.DeploymentTargetId,
                        WebServiceResourceDeployment.ResourceType,
                        updated.Id,
                        placement.DeploymentId,
                        updated.Exposure.GeneratedHostnameLabel(updated.Id)),
                ],
                session,
                cancellationToken);
            if (bindingsResult is GeneratedHostnameBindingError bindingsError)
                return bindingsError;
            generated = ((IReadOnlyList<HostnameBindingSnapshot>)bindingsResult.Value).Single();
        }

        return new ReplaceIngress(
            ResourceDeploymentIngressConfiguration.Create(
                publicTarget.IngressClassName,
                publicTarget.ClusterIssuerName,
                publicTarget.PublicBaseDomain,
                [generated.Hostname]));
    }

    private static UpdateWebServiceOutcome Error(UpdateWebServiceError error) => new(error);

    private sealed record ReplacementCompute(
        ResourceDeploymentComputeConfiguration? Value
    );

    private union ReplacementComputeOutcome(ReplacementCompute, ComputeProfileResolutionError);

    private union IngressChangeOutcome(
        ResourceDeploymentIngressChange,
        GeneratedDomainZoneError,
        GeneratedHostnameBindingError);
}

public sealed class UpdateWebServiceValidator : AbstractValidator<UpdateWebServiceRequest>
{
    public UpdateWebServiceValidator()
    {
        RuleFor(request => request.Id).NotEmpty();
        RuleFor(request => request.Body.Spec)
            .NotNull()
            .WithMessage("Web service specification is required.")
            .SetValidator(new WebServiceSpecDtoValidator());
        RuleFor(request => request.Body.Exposure).IsInEnum();
        // A missing value is 0, so a client that forgets it does not silently scale the service.
        RuleFor(request => request.Body.Replicas).InclusiveBetween(1, 1000);
        RuleFor(request => request.Body.ComputeProfileId)
            .MongoObjectId("Compute profile ID")
            .When(request => !string.IsNullOrWhiteSpace(request.Body.ComputeProfileId));
        RuleFor(request => request.Body.ExpectedRevision)
            .GreaterThan(0)
            .When(request => request.Body.ExpectedRevision is not null);
        RuleFor(request => request)
            .Must(request => CreateWebServiceRequestBodyValidator.HasPublicIngressTarget(
                request.Body.Spec?.Config?.PortMappings))
            .When(request => request.Body.Exposure is WebServiceExposureMode.Public)
            .WithMessage("Public web services require a TCP mapping with a numeric target port.");
    }
}
