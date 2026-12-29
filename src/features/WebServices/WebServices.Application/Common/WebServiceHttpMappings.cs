// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Contracts.HttpMapping;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Contracts.HttpMapping;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Contracts.HttpMapping;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Contracts.HttpMapping;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Contracts.HttpMapping;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Contracts.HttpMapping;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Application.Endpoints.Changes;
using Pole.Features.WebServices.Application.Endpoints.Hostnames;
using Pole.Features.WebServices.Application.Endpoints.Releases;
using Pole.Features.WebServices.Application.Queries;
using Pole.Features.WebServices.Application.Tokens;

namespace Pole.Features.WebServices.Application.Common;

public static class WebServiceHttpMappings
{
    public static HttpProblem MapError(WebServiceNotFound error) => MapWebServiceNotFound(error);

    public static HttpProblem MapError(WebServiceChangeNotFound error) => Problem(
        HttpStatusCode.NotFound,
        "web-services.change-not-found",
        "Web service change not found",
        ("webServiceId", error.WebServiceId),
        ("changeId", error.ChangeId));

    public static HttpProblem MapError(WebServiceDeploymentTokenNotFound error) =>
        MapWebServiceDeploymentTokenNotFound(error);

    // The connection may join a group the caller cannot read, so the answer does not identify it.
    public static HttpProblem MapError(WebServiceConnectionConflict error) => Problem(
        HttpStatusCode.Conflict,
        "web-services.connection-conflict",
        "Web service change would break a resource connection",
        ("webServiceId", error.WebServiceId));

    public static HttpProblem MapError(WebServiceDependencyUnavailable error) => Problem(
        HttpStatusCode.Conflict,
        "web-services.dependency-unavailable",
        "A configured dependency is unavailable",
        ("reasonCode", WebServiceDependencyDiagnostics.Code(error)));

    public static HttpProblem MapError(WebServiceUpdateConflict error) => error.Reason switch
    {
        WebServiceUpdateConflictReason.ExpectedRevisionConflict => Problem(
            HttpStatusCode.Conflict,
            "web-services.update.concurrent-change",
            "Web service changed concurrently",
            ("webServiceId", error.WebServiceId)),
        WebServiceUpdateConflictReason.SecretBindingsRequireRemoval => Problem(
            HttpStatusCode.Conflict,
            "web-services.secret-bindings-removal-required",
            "Remove Git-owned Secret bindings before deleting the WebService",
            ("webServiceId", error.WebServiceId)),
        WebServiceUpdateConflictReason.GitOwnedConfiguration => Problem(
            HttpStatusCode.Conflict,
            "web-services.git-owned",
            "Edit the desired configuration in its managing Git source",
            ("webServiceId", error.WebServiceId)),
        _ => throw new ArgumentOutOfRangeException(nameof(error.Reason)),
    };

    public static HttpProblem MapError(CreateWebServiceError error) => error switch
    {
        WebServiceNameAlreadyExists => Problem(
            HttpStatusCode.Conflict,
            "web-services.name-already-exists",
            "Web service name already exists"),
        ResourceGroupOwnershipError ownership => ResourceGroupContractHttpMappings.MapOwnershipError(ownership),
        DeploymentTargetNewWorkloadAdmissionError target => DeploymentTargetContractHttpMappings
            .MapNewWorkloadAdmissionError(target),
        DeploymentTargetPublicIngressAdmissionError target => DeploymentTargetContractHttpMappings
            .MapPublicIngressAdmissionError(target),
        ComputeProfileResolutionError compute => ComputeProfileContractHttpMappings.MapResolutionError(compute),
        GeneratedDomainZoneError zone => DomainContractHttpMappings.MapGeneratedZoneError(zone),
        GeneratedHostnameBindingError binding => DomainContractHttpMappings.MapGeneratedBindingError(binding),
        CreateResourceDeploymentError deployment => ResourceDeploymentContractHttpMappings.MapDeploymentError(
            deployment),
        ResourceRegistrationMutationError registration =>
            ResourceGroupContractHttpMappings.MapRegistrationMutationError(registration),
        QuotaExecutionError quota => QuotaContractHttpMappings.MapExecutionError(quota),
    };

    public static HttpProblem MapCommandError(WebServiceCommandError error) => error switch
    {
        WebServiceNameNotFound missing => MapNameNotFound(missing),
        WebServiceNameAlreadyExists => Problem(
            HttpStatusCode.Conflict,
            "web-services.name-already-exists",
            "Web service name already exists"),
        WebServiceReferenceUnavailable unavailable => Problem(
            HttpStatusCode.UnprocessableEntity,
            "web-services.reference-unavailable",
            "The web service refers to something that does not exist or that it cannot use",
            ("field", unavailable.Reference switch
            {
                WebServiceReference.IsolationScope => "placement.isolationScope",
                WebServiceReference.ComputeProfile => "placement.computeProfile",
                _ => throw new ArgumentOutOfRangeException(nameof(error)),
            }),
            ("name", unavailable.Name)),
        WebServiceIsDeleting deleting => MapUpdateUnavailable(deleting.WebServiceId),
        WebServiceUpdateUnavailable unavailable => MapUpdateUnavailable(unavailable.WebServiceId),
        WebServiceHasNoActiveDeployments empty => MapNoActiveDeployments(empty),
        WebServiceVersionChanged changed => Problem(
            HttpStatusCode.PreconditionFailed,
            "web-services.revision-changed",
            "Web service changed after you read it",
            ("webServiceId", changed.WebServiceId)),
        WebServiceChangedMeanwhile changed => MapError(new WebServiceUpdateConflict(changed.WebServiceId)),
        WebServiceImageMismatched { Reason: WebServiceImageMismatch.ImageRequired } mismatched => Problem(
            HttpStatusCode.BadRequest,
            "web-services.image-required",
            "The web service runs an image of its own, so the request must name one",
            ("webServiceId", mismatched.WebServiceId)),
        WebServiceImageMismatched mismatched => Problem(
            HttpStatusCode.BadRequest,
            "web-services.image-comes-from-build",
            "A build delivers the image of the web service, so the request must not name one",
            ("webServiceId", mismatched.WebServiceId)),
        WebServiceConnectionNameRequired required => Problem(
            HttpStatusCode.BadRequest,
            "web-services.connection-name-required",
            "Name the connection that this variable uses",
            ("environmentVariable", required.EnvironmentVariable)),
        WebServiceKeptConnectionConflict { EnvironmentVariable: { } variable } => Problem(
            HttpStatusCode.BadRequest,
            "web-services.kept-connection-conflict",
            "A connection that the web service keeps already uses this variable",
            ("environmentVariable", variable)),
        WebServiceKeptConnectionConflict => Problem(
            HttpStatusCode.BadRequest,
            "web-services.kept-connection-conflict",
            "The web service would use too many Secrets and connections together with those it keeps"),
        WebServiceConnectionsNotConfirmed unconfirmed => Problem(
            HttpStatusCode.Conflict,
            "web-services.connections-not-confirmed",
            "Read and confirm the connections that this deletion removes",
            ("webServiceId", unconfirmed.WebServiceId)),
        WebServiceConnectionConflict conflict => MapError(conflict),
        WebServiceDependencyUnavailable unavailable => MapError(unavailable),
        WebServiceUpdateConflict conflict => MapError(conflict),
        WebServiceHostnameAttachmentRemovalRequired attachment => Problem(
            HttpStatusCode.Conflict,
            "web-services.delete.managed-hostname-attachment",
            "Remove or detach the managed hostname binding before deleting the web service",
            ("webServiceId", attachment.WebServiceId),
            ("bindingId", attachment.BindingId)),
        SourceBuildWebServiceHasActiveJobs jobs => MapSourceBuildWebServiceHasActiveJobs(jobs),
        DeploymentTargetNewWorkloadAdmissionError target => DeploymentTargetContractHttpMappings
            .MapNewWorkloadAdmissionError(target),
        DeploymentTargetPublicIngressAdmissionError target => DeploymentTargetContractHttpMappings
            .MapPublicIngressAdmissionError(target),
        ComputeProfileResolutionError compute => ComputeProfileContractHttpMappings.MapResolutionError(compute),
        GeneratedDomainZoneError zone => DomainContractHttpMappings.MapGeneratedZoneError(zone),
        GeneratedHostnameBindingError binding => DomainContractHttpMappings.MapGeneratedBindingError(binding),
        ResourceRegistrationMutationError registration =>
            ResourceGroupContractHttpMappings.MapRegistrationMutationError(registration),
        CreateResourceDeploymentError deployment => ResourceDeploymentContractHttpMappings.MapDeploymentError(
            deployment),
        ResourceDeploymentMutationError deployment => ResourceDeploymentContractHttpMappings.MapMutationError(
            deployment),
        AdvanceResourceDeploymentRevisionError revision => ResourceDeploymentContractHttpMappings.MapRevisionError(
            revision),
        QuotaExecutionError quota => QuotaContractHttpMappings.MapExecutionError(quota),
        ActorDeclined declined => ActorHttpProblemMappings.MapActorDeclined(declined),
    };

    public static HttpProblem MapError(RedeployWebServiceError error) => error switch
    {
        WebServiceNameNotFound missing => MapNameNotFound(missing),
        WebServiceLifecycleMutationStateError state => MapLifecycleMutationStateError(state),
        ResourceDeploymentMutationError deployment => ResourceDeploymentContractHttpMappings.MapMutationError(
            deployment),
        WebServiceConnectionConflict conflict => MapError(conflict),
        WebServiceDependencyUnavailable unavailable => MapError(unavailable),
        WebServiceUpdateConflict conflict => MapError(conflict),
    };

    public static HttpProblem MapError(RollbackWebServiceError error) => error switch
    {
        WebServiceNameNotFound missing => MapNameNotFound(missing),
        RollbackWebServiceStateError state => MapRollbackStateError(state),
        ResourceDeploymentMutationError deployment => ResourceDeploymentContractHttpMappings.MapMutationError(
            deployment),
        WebServiceConnectionConflict conflict => MapError(conflict),
        WebServiceDependencyUnavailable unavailable => MapError(unavailable),
        WebServiceUpdateConflict conflict => MapError(conflict),
        QuotaExecutionError quota => QuotaContractHttpMappings.MapExecutionError(quota),
    };

    public static HttpProblem MapRollbackWebServicePublicSpecIncompatible(
        RollbackWebServicePublicSpecIncompatible incompatible) => Problem(
        HttpStatusCode.UnprocessableEntity,
        "web-services.rollback.public-spec-incompatible",
        "The historical web service specification cannot serve public ingress",
        ("webServiceId", incompatible.WebServiceId),
        ("targetRevision", incompatible.TargetRevision));

    public static HttpProblem MapError(UpdateWebServiceImageTagError error) => error switch
    {
        WebServiceImageTagStateError state => MapImageTagStateError(state),
        ResourceDeploymentMutationError deployment => ResourceDeploymentContractHttpMappings.MapMutationError(
            deployment),
        WebServiceConnectionConflict conflict => MapError(conflict),
        WebServiceDependencyUnavailable unavailable => MapError(unavailable),
        WebServiceUpdateConflict conflict => MapError(conflict),
    };

    public static HttpProblem MapError(WebServiceHostnameError error) => error switch
    {
        WebServiceNameNotFound missing => MapNameNotFound(missing),
        WebServiceLifecycleMutationStateError state => MapLifecycleMutationStateError(state),
        WebServiceHostnameAttachmentUnavailable unavailable => Problem(
            HttpStatusCode.Conflict,
            "web-services.private-hostname-unavailable",
            "Custom hostnames require public web-service exposure",
            ("webServiceId", unavailable.WebServiceId)),
        CustomHostnameBindingError hostname => DomainContractHttpMappings.MapCustomHostnameBindingError(hostname),
        CustomHostnameBindingGitOwned owned => DomainContractHttpMappings.MapCustomHostnameBindingGitOwned(owned),
        ResourceDeploymentMutationError deployment => ResourceDeploymentContractHttpMappings.MapMutationError(
            deployment),
        AdvanceResourceDeploymentRevisionError revision => ResourceDeploymentContractHttpMappings.MapRevisionError(
            revision),
        WebServiceConnectionConflict conflict => MapError(conflict),
        WebServiceDependencyUnavailable unavailable => MapError(unavailable),
        WebServiceUpdateConflict conflict => MapError(conflict),
    };

    private static HttpProblem MapLifecycleMutationStateError(WebServiceLifecycleMutationStateError error) =>
        error switch
        {
            WebServiceNotFound notFound => NotFoundProblem(notFound.WebServiceId),
            WebServiceUpdateUnavailable unavailable => MapUpdateUnavailable(unavailable.WebServiceId),
            WebServiceHasNoActiveDeployments empty => MapNoActiveDeployments(empty),
        };

    private static HttpProblem MapUpdateUnavailable(string webServiceId) => Problem(
        HttpStatusCode.Conflict,
        "web-services.update-unavailable",
        "Web service cannot be updated in its current lifecycle",
        ("webServiceId", webServiceId));

    private static HttpProblem MapNoActiveDeployments(WebServiceHasNoActiveDeployments empty) => Problem(
        HttpStatusCode.Conflict,
        "web-services.no-active-deployments",
        "Web service has no active resource deployments",
        ("webServiceId", empty.WebServiceId));

    // The same 404 the Mediator returns for a name outside the read scope.
    private static HttpProblem MapNameNotFound(WebServiceNameNotFound missing) => Problem(
        HttpStatusCode.NotFound,
        WebServiceGroupLocator.NotFound.Code,
        WebServiceGroupLocator.NotFound.Title,
        ("resourceName", missing.Name));

    private static HttpProblem MapWebServiceNotFound(WebServiceNotFound error) => NotFoundProblem(error.WebServiceId);

    // The same 404 the Mediator returns for a service outside the read scope.
    private static HttpProblem NotFoundProblem(string webServiceId) => Problem(
        HttpStatusCode.NotFound,
        WebServiceGroupLocator.NotFound.Code,
        WebServiceGroupLocator.NotFound.Title,
        (WebServiceGroupLocator.NotFound.ResourceIdName, webServiceId));

    private static HttpProblem MapWebServiceDeploymentTokenNotFound(WebServiceDeploymentTokenNotFound error) => Problem(
        HttpStatusCode.NotFound,
        "web-services.deployment-tokens.not-found",
        "Web service deployment token not found",
        ("tokenId", error.TokenId));

    private static HttpProblem MapRollbackStateError(RollbackWebServiceStateError error) => error switch
    {
        WebServiceNotFound notFound => NotFoundProblem(notFound.WebServiceId),
        WebServiceUpdateUnavailable unavailable => Problem(
            HttpStatusCode.Conflict,
            "web-services.update-unavailable",
            "Web service cannot be rolled back in its current lifecycle",
            ("webServiceId", unavailable.WebServiceId)),
        WebServiceReleaseNotFound release => Problem(
            HttpStatusCode.NotFound,
            "web-services.release-not-found",
            "Succeeded web service release was not found",
            ("webServiceId", release.WebServiceId),
            ("resourceRevision", release.ResourceRevision)),
        WebServiceRollbackRevisionNotEligible revision => Problem(
            HttpStatusCode.Conflict,
            "web-services.rollback-revision-not-eligible",
            "Rollback requires a succeeded release before the active revision",
            ("webServiceId", revision.WebServiceId),
            ("targetRevision", revision.TargetRevision)),
        WebServiceHasNoActiveDeployments empty => Problem(
            HttpStatusCode.Conflict,
            "web-services.no-active-deployments",
            "Web service has no active resource deployments",
            ("webServiceId", empty.WebServiceId)),
    };

    private static HttpProblem MapSourceBuildWebServiceHasActiveJobs(SourceBuildWebServiceHasActiveJobs error) =>
        Problem(
            HttpStatusCode.Conflict,
            "source-builds.web-service-has-active-jobs",
            "Wait for active source builds to finish before deleting this web service",
            ("webServiceId", error.WebServiceId));

    private static HttpProblem MapImageTagAuthorizationError(WebServiceImageTagAuthorizationError error) => error switch
    {
        WebServiceImageTagUnauthorized => Problem(
            HttpStatusCode.Unauthorized,
            "web-services.image-tag.unauthorized",
            "A user access token or service deployment token is required"),
        WebServiceImageTagForbidden => Problem(
            HttpStatusCode.Forbidden,
            "web-services.image-tag.forbidden",
            "The caller is not allowed to update web service image tags"),
    };

    private static HttpProblem MapImageTagStateError(WebServiceImageTagStateError error) => error switch
    {
        WebServiceNotFound notFound => NotFoundProblem(notFound.WebServiceId),
        WebServiceUpdateUnavailable unavailable => Problem(
            HttpStatusCode.Conflict,
            "web-services.update-unavailable",
            "Web service cannot be updated in its current lifecycle",
            ("webServiceId", unavailable.WebServiceId)),
        WebServiceHasNoActiveDeployments empty => Problem(
            HttpStatusCode.Conflict,
            "web-services.no-active-deployments",
            "Web service has no active resource deployments",
            ("webServiceId", empty.WebServiceId)),
        WebServiceImageTagAuthorizationError authorization => MapImageTagAuthorizationError(authorization),
    };

    private static HttpProblem Problem(
        HttpStatusCode status,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        (int)status,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: extensions.ToDictionary(extension => extension.Name, extension => extension.Value));
}
