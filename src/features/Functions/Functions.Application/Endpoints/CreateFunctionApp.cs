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
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Contracts.HttpMapping;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Contracts.HttpMapping;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Contracts.HttpMapping;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Contracts.HttpMapping;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Contracts.HttpMapping;
using Pole.Features.Secrets.Contracts;
using Pole.Functions.Protocol;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.Features.Functions.Application.Common.FunctionAppHttpMappings;

namespace Pole.Features.Functions.Application.Endpoints;

public static class CreateFunctionApp
{
    public static IEndpointRouteBuilder MapCreateFunctionAppEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                    IMediator mediator, [AsParameters] CreateFunctionAppRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        CreateFunctionAppResponse response => Results.Accepted(value: response),
                        CreateFunctionAppError error => MapCreateError(error),
                    });
                })
            .WithName("CreateFunctionApp")
            .WithAuditActions(FunctionAudit.Created)
            .Produces<CreateFunctionAppResponse>(StatusCodes.Status202Accepted);
        return app;
    }

    private static HttpProblem MapCreateError(CreateFunctionAppError error) => error switch
    {
        FunctionSecretReferenceRejected rejected => MapSecretReferenceRejected(rejected),
        DeploymentTargetNewWorkloadAdmissionError admission => DeploymentTargetContractHttpMappings
            .MapNewWorkloadAdmissionError(admission),
        ComputeProfileResolutionError resolution => ComputeProfileContractHttpMappings.MapResolutionError(resolution),
        CreateResourceDeploymentError deployment => ResourceDeploymentContractHttpMappings.MapDeploymentError(
            deployment),
        ResourceRegistrationMutationError registration =>
            ResourceGroupContractHttpMappings.MapRegistrationMutationError(registration),
        QuotaExecutionError quota => QuotaContractHttpMappings.MapExecutionError(quota),
    };
}

[RequiresTenantPermission(FunctionsPermissions.Write)]
public sealed record CreateFunctionAppRequest(
    [FromBody] CreateFunctionAppRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<CreateFunctionAppOutcome>, ITenantResourceGroupTarget
{
    string ITenantResourceGroupTarget.ResourceGroupId => Body.ResourceGroupId;
}

public sealed record CreateFunctionAppRequestBody(
    string Name,
    string FunctionRoute,
    string ResourceGroupId,
    FunctionRevisionRequest Spec,
    ImmutableHashSet<string> Tags,
    string? ComputeProfileId = null,
    FunctionPlacementRequest? Placement = null
);

public sealed record FunctionPlacementRequest(
    string? IsolationScopeId
);

public sealed record FunctionRevisionRequest(
    FunctionImageRequest Image,
    FunctionConfiguration Configuration,
    FunctionResources Resources,
    FunctionScalingPolicy Scaling,
    ImmutableList<FunctionHandlerRequest> Handlers,
    bool InternetAccess = false
) : IFunctionSpecValues
{
    public FunctionRevisionSpecInput ToDomain() => new(
        new FunctionImage(Image.Server, Image.Name, Image.Tag, Digest: null, PullSecretName: null),
        PoleFunctionProtocol.Version,
        Configuration,
        Resources,
        Scaling,
        Handlers.ToDomain(),
        InternetAccess);
}

public sealed record CreateFunctionAppResponse(
    string FunctionAppId,
    string RevisionId,
    int RevisionNumber,
    PlacementSummaryDto Placement
);

public union CreateFunctionAppError(
    FunctionSecretReferenceRejected,
    DeploymentTargetNewWorkloadAdmissionError,
    ComputeProfileResolutionError,
    CreateResourceDeploymentError,
    ResourceRegistrationMutationError,
    QuotaExecutionError);

public union CreateFunctionAppOutcome(CreateFunctionAppResponse, CreateFunctionAppError);

public sealed class CreateFunctionAppHandler(
    IQuotaAdmissionExecutor quotaAdmissionExecutor,
    TimeProvider timeProvider,
    AdmitDeploymentTargetForNewWorkload admitDeploymentTarget,
    ResolveComputeProfile resolveComputeProfile,
    CreateResourceDeployment createResourceDeployment,
    IResourceRegistrar resourceRegistrar,
    PersistCreatedFunctionApp persistCreatedFunctionApp,
    AdmitConsumerSecretReferences admitSecrets,
    AppendTenantAuditRecord appendAuditRecord
) : IMediatorOutcomeHandler<CreateFunctionAppRequest, CreateFunctionAppOutcome>
{
    public async Task<CreateFunctionAppOutcome> HandleAsync(
        CreateFunctionAppRequest request,
        CancellationToken cancellationToken = default)
    {
        var targetResult = await admitDeploymentTarget(
            new DeploymentTargetAdmissionRequest(
                request.TenantId,
                FunctionResourceDeployment.ResourceType,
                request.Body.Placement?.IsolationScopeId,
                ExplicitDeploymentTargetId: null,
                DeploymentTargetRequiredCapabilities.None,
                FunctionResourceDeployment.GatewaySourceName),
            cancellationToken);
        if (targetResult is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new CreateFunctionAppError(targetError);
        var target = (DeploymentTargetLookupDto)targetResult.Value;

        var spec = request.Body.Spec.ToDomain();
        var computeResult = await resolveComputeProfile(
            new ComputeProfileResolutionRequest(
                request.Body.ComputeProfileId,
                target.Id,
                request.TenantId,
                FunctionResourceDeployment.ResourceType),
            cancellationToken);
        if (computeResult is ComputeProfileResolutionError computeError)
            return new CreateFunctionAppError(computeError);

        var compute = (ResolvedComputeProfile)computeResult.Value;
        var createOptions = FunctionAppFactory.DefaultCreateOptions;
        var deploymentId = ObjectId.GenerateNewId().ToString();
        var admittedQuota = FunctionQuotaAllocation.FromRevision(spec.ToRevisionSpec());

        return await quotaAdmissionExecutor.ExecuteOutcomeAsync(
            new ExecuteQuotaAdmissionRequest<FunctionQuotaAllocation, CreateFunctionAppOutcome>(
                TenantId: request.TenantId,
                ResourceKey: FunctionAppQuotaResourceKey.Create(createOptions.FunctionAppId),
                Mutation: new CreateQuotaMutation<FunctionQuotaAllocation>(admittedQuota),
                QuotaError: quotaError => new CreateFunctionAppError(quotaError),
                MutationCallback: async (transaction, ct) =>
                {
                    var registration = await resourceRegistrar.RegisterAsync(
                        new RegisterResourceRequest(
                            TenantId: request.TenantId,
                            ResourceGroupId: request.Body.ResourceGroupId,
                            Resource: new ResourceRegistrationDescriptor(
                                FunctionResourceDeployment.ResourceType,
                                createOptions.FunctionAppId,
                                request.Body.Name)),
                        session: transaction.Session,
                        cancellationToken: ct);
                    if (registration is ResourceRegistrationMutationError registrationError)
                        return transaction.Abort(new CreateFunctionAppError(registrationError));
                    var deploymentResult = await createResourceDeployment(
                        new CreateResourceDeploymentRequest(
                            deploymentId,
                            request.TenantId,
                            FunctionResourceDeployment.ResourceType,
                            createOptions.FunctionAppId,
                            request.Body.ResourceGroupId,
                            IsolationScopeId: request.Body.Placement?.IsolationScopeId,
                            ToResolvedResourceDeploymentTarget(target),
                            compute.ToFunctionResourceDeploymentConfiguration(spec.Resources),
                            Storage: null,
                            ResourcePlacementCapability.SingleTarget),
                        transaction.Session,
                        ct);
                    if (deploymentResult is CreateResourceDeploymentError deploymentError)
                        return transaction.Abort(new CreateFunctionAppError(deploymentError));
                    var placement = (PlacementSummaryDto)deploymentResult.Value;

                    var created = FunctionAppFactory.Create(
                        request.TenantId,
                        request.Body.ResourceGroupId,
                        new FunctionPlacementIdentity(
                            placement.DeploymentId,
                            placement.RuntimeCellId,
                            placement.DeploymentTargetId),
                        request.Body.Name,
                        request.Body.FunctionRoute,
                        spec,
                        request.Body.Tags,
                        timeProvider.GetUtcNow(),
                        createOptions);
                    await persistCreatedFunctionApp(transaction.Session, created, ct);
                    var admitted = await admitSecrets(
                        new AdmitConsumerSecretReferencesRequest(
                            request.TenantId,
                            request.Body.ResourceGroupId,
                            placement.IsolationScopeId,
                            FunctionResourceDeployment.ResourceType,
                            created.FunctionApp.Id,
                            [],
                            FunctionSecretReferences.From(created.Revision.Spec.Configuration),
                            ConsumerSecretAvailabilityPolicy.RequireAvailable,
                            PreviousSecretReferenceRetention.DoNotRetain),
                        transaction.Session,
                        ct);
                    if (admitted is ConsumerSecretReferenceUnavailable unavailable)
                        return transaction.Abort(
                            new CreateFunctionAppError(new FunctionSecretReferenceRejected(unavailable.Reason)));

                    await appendAuditRecord(
                        FunctionAudit.Record(
                            created.FunctionApp,
                            FunctionAudit.Created,
                            FunctionAudit.User(request.User),
                            FunctionAudit.CreationChanges(created.Revision.Spec, compute.DisplayName)),
                        transaction.Session,
                        ct);

                    return transaction.Commit(
                        new CreateFunctionAppResponse(
                            created.FunctionApp.Id,
                            created.Revision.Id,
                            created.Revision.RevisionNumber,
                            placement));
                }),
            cancellationToken: cancellationToken);
    }

    private static ResolvedResourceDeploymentTarget
        ToResolvedResourceDeploymentTarget(DeploymentTargetLookupDto target) => new(
        target.Id,
        target.WorkloadConfiguration.Revision,
        target.WorkloadConfiguration.Ingress is { } ingress
            ? ResourceDeploymentIngressConfiguration.Create(
                ingress.IngressClassName,
                ingress.ClusterIssuerName,
                ingress.PublicBaseDomain,
                [])
            : null);
}

public sealed class CreateFunctionAppRequestValidator : AbstractValidator<CreateFunctionAppRequest>
{
    public CreateFunctionAppRequestValidator() => RuleFor(request => request.Body)
        .NotNull()
        .SetValidator(new CreateFunctionAppRequestBodyValidator());
}

public sealed class CreateFunctionAppRequestBodyValidator : AbstractValidator<CreateFunctionAppRequestBody>
{
    public CreateFunctionAppRequestBodyValidator()
    {
        RuleFor(body => body.Name)
            .Must(FunctionAppName.IsValid)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase " +
                $"letters, digits and hyphens (maximum {FunctionAppName.MaximumLength} characters).");
        RuleFor(body => body.FunctionRoute)
            .Cascade(CascadeMode.Stop)
            .Must(route => !FunctionRoute.IsReserved(route))
            .WithMessage("Function route is reserved.")
            .Must(FunctionRoute.IsValid)
            .WithMessage(
                "Function route must start with a lowercase letter, end with a letter or digit, and contain only " +
                $"lowercase letters, digits and hyphens ({FunctionRoute.MinimumLength} to " +
                $"{FunctionRoute.MaximumLength} characters).");
        RuleFor(body => body.ResourceGroupId).NotEmpty().MongoObjectId("Resource group ID");
        RuleFor(body => body.Spec).NotNull().SetValidator(new FunctionRevisionSpecInputValidator());
        RuleFor(body => body.Tags).NotNull();
        When(
            body => body.Placement is not null,
            () => RuleFor(body => body.Placement!.IsolationScopeId).OptionalMongoObjectId("Isolation scope ID"));
        RuleFor(body => body.ComputeProfileId).OptionalMongoObjectId("Compute profile ID");
    }
}

public sealed class FunctionRevisionSpecInputValidator : AbstractValidator<FunctionRevisionRequest>
{
    public FunctionRevisionSpecInputValidator()
    {
        this.FunctionSpecRules();
        RuleFor(spec => spec.Configuration).NotNull().SetValidator(new FunctionConfigurationValidator());
    }
}
