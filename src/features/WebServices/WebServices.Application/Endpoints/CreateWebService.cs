// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Domains.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;

namespace Pole.Features.WebServices.Application.Endpoints;

public static class CreateWebService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapCreateWebServiceEndpoint()
        {
            app.MapPost(
                    "/",
                    async (
                            IMediator mediator, [AsParameters] CreateWebServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            CreateWebServiceResponse value => Results.Accepted(value: value),
                            CreateWebServiceError error => MapError(error),
                        }))
                .WithName("CreateWebService")
                .WithAuditActions(WebServiceAudit.Created)
                .Produces<CreateWebServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record CreateWebServiceTargetUnavailable(
    string DeploymentTargetId
);

public union CreateWebServicePlacementError(
    NoDeploymentTargetAcceptsWorkloads,
    NoDeploymentTargetAcceptsPublicWorkloads,
    DeploymentTargetSelectionRequired,
    CreateWebServiceTargetUnavailable);

public union CreateWebServiceError(
    WebServiceNameAlreadyExists,
    ResourceGroupOwnershipError,
    CreateWebServicePlacementError,
    ComputeProfileResolutionError,
    GeneratedDomainZoneError,
    GeneratedHostnameBindingError,
    CreateResourceDeploymentError,
    ResourceRegistrationMutationError,
    QuotaExecutionError);

public union CreateWebServiceOutcome(CreateWebServiceResponse, CreateWebServiceError);

public sealed class CreateWebServiceHandler(
    GetResourceGroupOwnership getResourceGroupOwnership,
    ListEligibleDeploymentTargetsForNewWorkload listEligibleWorkloads,
    ListEligiblePublicIngressDeploymentTargetsForNewWorkload listEligibleTargets,
    ResolveComputeProfile resolveComputeProfile,
    IQuotaAdmissionExecutor quotaAdmissionExecutor,
    GetOrCreateGeneratedDomainZones getOrCreateGeneratedDomainZones,
    CreateGeneratedHostnameBindings createGeneratedHostnameBindings,
    CreateResourceDeployment createResourceDeployment,
    IResourceRegistrar resourceRegistrar,
    PersistCreatedWebService persistCreatedWebService,
    PersistCurrentWebServiceRelease persistCurrentWebServiceRelease,
    AppendTenantAuditRecord appendAuditRecord,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<CreateWebServiceRequest, CreateWebServiceOutcome>
{
    public async Task<CreateWebServiceOutcome> HandleAsync(
        CreateWebServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var ownership = await getResourceGroupOwnership(
            request.TenantId,
            request.Body.ResourceGroupId,
            cancellationToken);
        if (ownership is ResourceGroupOwnershipError ownershipError)
            return Error(new CreateWebServiceError(ownershipError));

        var resourceGroup = (ResourceGroupOwnership)ownership.Value;

        var isolationScopeId = request.Body.Placement.IsolationScopeId ?? resourceGroup.DefaultIsolationScopeId;
        var targetResult = await ResolveTargetAsync(
            request.TenantId,
            isolationScopeId,
            request.Body.Placement.DeploymentTargetId?.Trim(),
            request.Body.Exposure,
            cancellationToken);
        if (targetResult is CreateWebServicePlacementError targetError)
            return Error(new CreateWebServiceError(targetError));

        var target = (ResolvedResourceDeploymentTarget)targetResult.Value;
        var computeResult = await resolveComputeProfile(
            new ComputeProfileResolutionRequest(
                request.Body.Placement.ComputeProfileId,
                target.DeploymentTargetId,
                request.TenantId,
                WebServiceResourceDeployment.ResourceType),
            cancellationToken);
        if (computeResult is ComputeProfileResolutionError computeError)
            return Error(new CreateWebServiceError(computeError));

        var compute = ((ResolvedComputeProfile)computeResult.Value).ToResourceDeploymentConfiguration();
        var options = WebServiceFactory.DefaultOptions with
        {
            Tags = request.Body.Tags,
            Lifecycle = request.Body.CreationMode == WebServiceCreationMode.SourceBuild
                ? new PreparedWebServiceLifecycle()
                : new ActiveWebServiceLifecycle(),
        };
        var spec = request.Body.Spec.ToDomain();
        var quotaInput = WebServiceDeploymentWorkflow.ToQuotaInput(compute, request.Body.Replicas, spec);

        return await quotaAdmissionExecutor.ExecuteOutcomeAsync<WebServiceQuotaInput, CreateWebServiceOutcome>(
            new ExecuteQuotaAdmissionRequest<WebServiceQuotaInput, CreateWebServiceOutcome>(
                TenantId: request.TenantId,
                ResourceKey: WebServiceQuotaResourceKey.Create(options.Id),
                Mutation: new CreateQuotaMutation<WebServiceQuotaInput>(quotaInput),
                QuotaError: quotaError => Error(new CreateWebServiceError(quotaError)),
                MutationCallback: (transaction, ct) => PersistAsync(
                    request,
                    isolationScopeId,
                    spec,
                    options,
                    target,
                    compute,
                    transaction,
                    ct)),
            cancellationToken: cancellationToken);
    }

    private async Task<ResolveTargetOutcome> ResolveTargetAsync(
        string tenantId,
        string isolationScopeId,
        string? requestedTargetId,
        WebServiceExposureMode exposureMode,
        CancellationToken cancellationToken)
    {
        var workloadTargets = (await listEligibleWorkloads(cancellationToken))
            .Where(target => target.AcceptsWorkloads && !target.DeletionRequested && target.Enabled)
            .ToArray();
        if (workloadTargets.Length == 0)
            return new CreateWebServicePlacementError(new NoDeploymentTargetAcceptsWorkloads());

        var eligible = exposureMode is WebServiceExposureMode.Public
            ? (await listEligibleTargets(
                new DeploymentTargetAdmissionRequest(
                    tenantId,
                    WebServiceResourceDeployment.ResourceType,
                    isolationScopeId,
                    ExplicitDeploymentTargetId: null,
                    DeploymentTargetRequiredCapabilities.PublicIngress),
                cancellationToken)).Select(target => new ResolvedResourceDeploymentTarget(
                target.DeploymentTargetId,
                target.WorkloadConfigurationRevision,
                ResourceDeploymentIngressConfiguration.Create(
                    target.IngressClassName,
                    target.ClusterIssuerName,
                    target.PublicBaseDomain,
                    [])))
            .ToArray()
            : workloadTargets.Select(target =>
                    new ResolvedResourceDeploymentTarget(target.Id, target.WorkloadConfiguration.Revision, null))
                .ToArray();

        if (!string.IsNullOrEmpty(requestedTargetId))
            return eligible.SingleOrDefault(target => target.DeploymentTargetId == requestedTargetId) is { } requested
                ? requested
                : new CreateWebServicePlacementError(new CreateWebServiceTargetUnavailable(requestedTargetId));

        return eligible switch
        {
            [var only] => only,
            [] => new CreateWebServicePlacementError(new NoDeploymentTargetAcceptsPublicWorkloads()),
            _ => new CreateWebServicePlacementError(
                new DeploymentTargetSelectionRequired(eligible.Select(target => target.DeploymentTargetId).ToArray())),
        };
    }

    private async Task<CreateDeploymentRequestOutcome> CreateDeploymentRequestAsync(
        WebService webService,
        ResolvedResourceDeploymentTarget target,
        ResourceDeploymentComputeConfiguration compute,
        int replicas,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var deploymentId = ObjectId.GenerateNewId().ToString();
        if (target.Ingress is { } ingress)
        {
            var zonesResult = await getOrCreateGeneratedDomainZones(
                [
                    new GetOrCreateGeneratedZoneRequest(
                        webService.TenantId,
                        target.DeploymentTargetId,
                        ingress.PublicBaseDomain!,
                        target.WorkloadConfigurationRevision),
                ],
                session,
                cancellationToken);
            if (zonesResult is GeneratedDomainZoneError zonesError)
                return new CreateWebServiceError(zonesError);

            var zone = ((IReadOnlyList<TenantDomainZoneSnapshot>)zonesResult.Value).Single();
            var bindingsResult = await createGeneratedHostnameBindings(
                [
                    new CreateGeneratedHostnameBindingRequest(
                        webService.TenantId,
                        zone.Id,
                        target.DeploymentTargetId,
                        WebServiceResourceDeployment.ResourceType,
                        webService.Id,
                        deploymentId,
                        webService.Exposure.GeneratedHostnameLabel(webService.Id)),
                ],
                session,
                cancellationToken);
            if (bindingsResult is GeneratedHostnameBindingError bindingsError)
                return new CreateWebServiceError(bindingsError);

            var binding = ((IReadOnlyList<HostnameBindingSnapshot>)bindingsResult.Value).Single();
            target = target with
            {
                Ingress = ResourceDeploymentIngressConfiguration.Create(
                    ingress.IngressClassName,
                    ingress.ClusterIssuerName,
                    ingress.PublicBaseDomain,
                    [binding.Hostname]),
            };
        }

        return new CreateResourceDeploymentRequest(
            deploymentId,
            webService.TenantId,
            WebServiceResourceDeployment.ResourceType,
            webService.Id,
            webService.ResourceGroupId,
            webService.IsolationScopeId,
            target,
            compute,
            Storage: null,
            ResourcePlacementCapability.SingleTarget,
            replicas,
            webService.ActiveRevision,
            DeferredActivation: webService.Lifecycle is PreparedWebServiceLifecycle);
    }

    private async Task<QuotaAdmissionTransactionDecision<CreateWebServiceOutcome>> PersistAsync(
        CreateWebServiceRequest request,
        string isolationScopeId,
        WebServiceSpec spec,
        WebServiceFactory.CreateOptions options,
        ResolvedResourceDeploymentTarget target,
        ResourceDeploymentComputeConfiguration compute,
        QuotaAdmissionTransactionContext<CreateWebServiceOutcome> transaction,
        CancellationToken cancellationToken)
    {
        var webService = WebServiceFactory.Create(
            request.Body.Name,
            request.TenantId,
            request.Body.ResourceGroupId,
            isolationScopeId,
            spec,
            WebServiceExposure.Create(request.Body.Exposure),
            options);

        var deploymentRequestResult = await CreateDeploymentRequestAsync(
            webService,
            target,
            compute,
            request.Body.Replicas,
            transaction.Session,
            cancellationToken);
        if (deploymentRequestResult is CreateWebServiceError requestError)
            return Abort(transaction, requestError);

        var deploymentRequest = (CreateResourceDeploymentRequest)deploymentRequestResult.Value;
        var registration = await resourceRegistrar.RegisterAsync(
            new RegisterResourceRequest(
                TenantId: webService.TenantId,
                ResourceGroupId: webService.ResourceGroupId,
                Resource: new ResourceRegistrationDescriptor(
                    WebServiceResourceDeployment.ResourceType,
                    webService.Id,
                    webService.Name)),
            session: transaction.Session,
            cancellationToken: cancellationToken);
        if (registration is ResourceRegistrationMutationError registrationError)
            return Abort(transaction, new CreateWebServiceError(registrationError));

        var deploymentResult = await createResourceDeployment(
            deploymentRequest,
            transaction.Session,
            cancellationToken);
        if (deploymentResult is CreateResourceDeploymentError deploymentError)
            return Abort(transaction, new CreateWebServiceError(deploymentError));
        var placement = (PlacementSummaryDto)deploymentResult.Value;

        var eventCore = EventCore.Create(webService.TenantId);
        var createdEvent = webService.ToCreateEvent(WebServiceDeploymentWorkflow.ToEventDeployment(placement));
        var persisted = await persistCreatedWebService(
            transaction.Session,
            webService,
            createdEvent,
            cancellationToken);
        if (persisted.Value is WebServiceNameAlreadyExists duplicate)
            return Abort(transaction, new CreateWebServiceError(duplicate));

        var changes = WebServiceAudit.CreationChanges(webService, [WebServiceAudit.Placement(placement)]);
        await appendAuditRecord(
            WebServiceAudit.Record(webService, WebServiceAudit.Created, WebServiceAudit.User(request.User), changes),
            transaction.Session,
            cancellationToken);

        if (webService.Lifecycle is PreparedWebServiceLifecycle)
            return transaction.Commit(
                new CreateWebServiceOutcome(new CreateWebServiceResponse(webService.Id, placement)));

        var release = WebServiceReleaseFactory.CreatePending(
            webService.TenantId,
            webService.Id,
            webService.ActiveRevision,
            WebServiceReleaseAction.Create,
            request.User.UserId,
            request.User.Email,
            webService.Spec,
            WebServiceDeploymentWorkflow.ToReleaseDeployment(placement),
            eventCore.TraceId,
            eventCore.CorrelationId,
            new WebServiceReleaseFactory.CreateOptions(
                ObjectId.GenerateNewId().ToString(),
                timeProvider.GetUtcNow().UtcDateTime),
            webService.Exposure,
            changes: WebServiceAudit.ReleaseChanges(changes));
        await persistCurrentWebServiceRelease(transaction.Session, release, cancellationToken);

        return transaction.Commit(new CreateWebServiceOutcome(new CreateWebServiceResponse(webService.Id, placement)));
    }

    private static CreateWebServiceOutcome Error(CreateWebServiceError error) => new(error);

    private static QuotaAdmissionTransactionDecision<CreateWebServiceOutcome> Abort(
        QuotaAdmissionTransactionContext<CreateWebServiceOutcome> transaction,
        CreateWebServiceError error) => transaction.Abort(Error(error));

    private union ResolveTargetOutcome(ResolvedResourceDeploymentTarget, CreateWebServicePlacementError);

    private union CreateDeploymentRequestOutcome(CreateResourceDeploymentRequest, CreateWebServiceError);
}

[RequiresTenantPermission(WebServicesPermissions.Write)]
public sealed record CreateWebServiceRequest(
    [FromBody] CreateWebServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<CreateWebServiceOutcome>, ITenantResourceGroupTarget
{
    string ITenantResourceGroupTarget.ResourceGroupId => Body.ResourceGroupId;
}

public sealed record CreateWebServiceRequestBody(
    string Name,
    string ResourceGroupId,
    WebServiceSpecDto Spec,
    WebServicePlacementRequest Placement,
    ImmutableHashSet<string> Tags,
    [property: JsonConverter(typeof(WebServiceExposureModeJsonConverter))]
    WebServiceExposureMode Exposure = WebServiceExposureMode.Private,
    WebServiceCreationMode CreationMode = WebServiceCreationMode.Image,
    int Replicas = 1
);

public enum WebServiceCreationMode { Image, SourceBuild }

public sealed class WebServiceExposureModeJsonConverter : JsonStringEnumConverter<WebServiceExposureMode>
{
    public WebServiceExposureModeJsonConverter() : base(allowIntegerValues: false)
    {
    }
}

/// <summary>
///     The one place where a web service runs. Without a deployment target, the only eligible target is used.
/// </summary>
public sealed record WebServicePlacementRequest(
    string? IsolationScopeId = null,
    string? DeploymentTargetId = null,
    string? ComputeProfileId = null
);

public sealed record CreateWebServiceResponse(
    string WebServiceId,
    PlacementSummaryDto Placement
);

public sealed class CreateWebServiceRequestValidator : AbstractValidator<CreateWebServiceRequest>
{
    public CreateWebServiceRequestValidator()
    {
        RuleFor(request => request.Body).SetValidator(new CreateWebServiceRequestBodyValidator());
    }
}

public sealed class CreateWebServiceRequestBodyValidator : AbstractValidator<CreateWebServiceRequestBody>
{
    public CreateWebServiceRequestBodyValidator()
    {
        RuleFor(body => body.Name)
            .Must(WebServiceName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (maximum {WebServiceName.MaximumLength} characters).");
        RuleFor(body => body.CreationMode).IsInEnum();
        RuleFor(body => body)
            .Must(body =>
                body.Spec is null || body.CreationMode == WebServiceCreationMode.SourceBuild == body.Spec.Image is null)
            .WithMessage("Provide an image for image mode; source build mode must omit the image.");
        RuleFor(body => body.ResourceGroupId).NotEmpty().MongoObjectId("Resource group ID");
        RuleFor(body => body.Spec).NotNull().SetValidator(new WebServiceSpecDtoValidator());
        RuleFor(body => body.Spec)
            .Must(spec => spec?.Config is null || ((spec.Config.ConnectionEnvironmentReferences?.Count ?? 0) == 0 &&
                (spec.Config.SecretEnvironmentReferences?.Count ?? 0) == 0))
            .WithMessage("Create the web service before authorizing dependency references.");
        RuleFor(body => body.Placement).NotNull().SetValidator(new WebServicePlacementRequestValidator());
        RuleFor(body => body.Replicas).InclusiveBetween(1, 1000);
        RuleFor(body => body.Exposure).IsInEnum();
        RuleFor(body => body)
            .Must(body => body.Exposure is not WebServiceExposureMode.Public ||
                HasPublicIngressTarget(body.Spec?.Config?.PortMappings))
            .WithMessage("Public web services require a numeric TCP target port for their routed service port.");
    }

    internal static bool HasPublicIngressTarget(ImmutableList<PortMappingDto>? mappings)
    {
        var mapping = mappings?.FirstOrDefault();
        return mapping is not null &&
            WebServicePublicIngressPort.TryResolve(mapping.Protocol, mapping.TargetPort, out _);
    }
}

public sealed class WebServicePlacementRequestValidator : AbstractValidator<WebServicePlacementRequest>
{
    public WebServicePlacementRequestValidator()
    {
        RuleFor(placement => placement.IsolationScopeId).OptionalMongoObjectId("Isolation scope ID");
        RuleFor(placement => placement.DeploymentTargetId).OptionalMongoObjectId("Deployment target ID");
        RuleFor(placement => placement.ComputeProfileId).OptionalMongoObjectId("Compute profile ID");
    }
}

public sealed class WebServiceSpecDtoValidator : AbstractValidator<WebServiceSpecDto>
{
    public WebServiceSpecDtoValidator()
    {
        When(
            spec => spec.Image is not null,
            () =>
            {
                RuleFor(spec => spec.Image!.Server).NotEmpty().MaximumLength(255);
                RuleFor(spec => spec.Image!.Name).NotEmpty().MaximumLength(255);
                RuleFor(spec => spec.Image!.Tag).NotEmpty().MaximumLength(100);
            });

        RuleFor(spec => spec.Probes).NotNull().SetValidator(new WebServiceProbeSpecDtoValidator());

        RuleFor(spec => spec.Metrics!)
            .SetValidator(new WebServiceMetricsDtoValidator())
            .When(spec => spec.Metrics is not null);

        RuleFor(spec => spec.Config).NotNull();
        When(
            spec => spec.Config is not null,
            () =>
            {
                RuleFor(spec => spec.Config.PortMappings).NotNull();
                RuleForEach(spec => spec.Config.PortMappings)
                    .NotNull()
                    .SetValidator(new WebServicePortMappingDtoValidator());
            });
        RuleFor(spec => spec.Config)
            .Must(ValidDependencyReferences)
            .WithMessage("Use distinct environment names and valid logical connection or Secret references.");
    }

    private static bool ValidDependencyReferences(WebServiceConfigDto? config)
    {
        if (config is null)
            return true;
        var connections = config.ConnectionEnvironmentReferences;
        var secrets = config.SecretEnvironmentReferences;
        if (connections is null || secrets is null || config.EnvironmentVariables is null)
            return false;
        if (connections.Count + secrets.Count > 64)
            return false;
        var names = config.EnvironmentVariables.Keys.Concat(connections.Keys).Concat(secrets.Keys).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || connections.Keys
                .Concat(secrets.Keys)
                .Any(name => name.Length > 128 || !Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$")))
            return false;
        return connections.Values.All(reference => reference is not null &&
                ObjectId.TryParse(reference.ConnectionId, out _) &&
                ((reference.ValueKind is "Host" or "Port" && reference.ConfigurationKey is null) ||
                    (reference.ValueKind == "Configuration" && !string.IsNullOrWhiteSpace(reference.ConfigurationKey) &&
                        reference.ConfigurationKey.Length <= 128 &&
                        !reference.ConfigurationKey.Any(char.IsControl)))) &&
            secrets.Values.All(reference => reference is not null && ObjectId.TryParse(reference.SecretId, out _) &&
                reference.Key is { Length: > 0 and <= 253 } && Regex.IsMatch(reference.Key, "^[A-Za-z0-9._-]+$"));
    }
}

public sealed class WebServiceProbeSpecDtoValidator : AbstractValidator<ProbeSpecDto>
{
    public WebServiceProbeSpecDtoValidator()
    {
        RuleFor(probes => probes.Startup).NotNull().SetValidator(new WebServiceProbeConfigDtoValidator());
        RuleFor(probes => probes.Liveness).NotNull().SetValidator(new WebServiceProbeConfigDtoValidator());
        RuleFor(probes => probes.Readiness).NotNull().SetValidator(new WebServiceProbeConfigDtoValidator());
    }
}

public sealed class WebServiceProbeConfigDtoValidator : AbstractValidator<ProbeConfigDto>
{
    public WebServiceProbeConfigDtoValidator()
    {
        RuleFor(probe => probe.Path).NotEmpty().MaximumLength(200);
        RuleFor(probe => probe.Port).NotEmpty().MaximumLength(10);
        RuleFor(probe => probe.InitialDelaySeconds).InclusiveBetween(0, 300);
        RuleFor(probe => probe.PeriodSeconds).InclusiveBetween(1, 120);
        RuleFor(probe => probe.TimeoutSeconds).InclusiveBetween(1, 60);
        RuleFor(probe => probe.FailureThreshold).InclusiveBetween(1, 10);
        RuleFor(probe => probe.SuccessThreshold).InclusiveBetween(1, 10);
    }
}

public sealed class WebServiceMetricsDtoValidator : AbstractValidator<WebServiceMetricsDto>
{
    public WebServiceMetricsDtoValidator()
    {
        RuleFor(metrics => metrics.Port).InclusiveBetween(1, 65535);
        RuleFor(metrics => metrics.Path)
            .Must(WebServiceMetrics.IsValidPath)
            .WithMessage(
                $"Use a URL path that starts with / and has no query, up to {WebServiceMetrics.MaximumPathLength} characters.");
    }
}

public sealed class WebServicePortMappingDtoValidator : AbstractValidator<PortMappingDto>
{
    public WebServicePortMappingDtoValidator()
    {
        RuleFor(mapping => mapping.ServicePort).InclusiveBetween(1, 65535);
        RuleFor(mapping => mapping.TargetPort).NotEmpty().MaximumLength(10);
        RuleFor(mapping => mapping.Protocol)
            .Must(protocol => protocol is "TCP" or "UDP" or "SCTP")
            .WithMessage("Use a supported port protocol: TCP, UDP or SCTP.");
        RuleFor(mapping => mapping.Name).NotNull();
    }
}
