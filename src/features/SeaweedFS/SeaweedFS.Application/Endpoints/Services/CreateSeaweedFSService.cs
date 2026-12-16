// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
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
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.DeploymentTargets.Contracts.HttpMapping.DeploymentTargetContractHttpMappings;
using static Pole.Features.Quotas.Contracts.HttpMapping.QuotaContractHttpMappings;
using static Pole.Features.ResourceDeployments.Contracts.HttpMapping.ResourceDeploymentContractHttpMappings;
using static Pole.Features.ResourceGroups.Contracts.HttpMapping.ResourceGroupContractHttpMappings;
using ComputeHttpMappings = Pole.Features.ComputeProfiles.Contracts.HttpMapping.ComputeProfileContractHttpMappings;
using StorageHttpMappings = Pole.Features.StorageProfiles.Contracts.HttpMapping.StorageProfileContractHttpMappings;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

public static class CreateSeaweedFSService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapCreateSeaweedFSServiceEndpoint()
        {
            app.MapPost(
                    "/",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] CreateSeaweedFSServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            CreateSeaweedFSServiceResponse response => Results.Accepted(value: response),
                            SeaweedFSServiceNameAlreadyExists error =>
                                SeaweedFSHttpMappings.MapNameAlreadyExists(error),
                            DeploymentTargetNewWorkloadAdmissionError error => MapNewWorkloadAdmissionError(error),
                            SeaweedFSRuntimeClassUnsupported => SeaweedFSHttpMappings.Problem(
                                422,
                                "runtime-class-unsupported",
                                "Select a compute profile without a runtime class for SeaweedFS"),
                            ComputeProfileResolutionError error => ComputeHttpMappings.MapResolutionError(error),
                            StorageProfileResolutionError error => StorageHttpMappings.MapResolutionError(error),
                            CreateResourceDeploymentError error => MapDeploymentError(error),
                            ResourceRegistrationMutationError error => MapRegistrationMutationError(error),
                            QuotaExecutionError error => MapExecutionError(error),
                            ManagedSecretEncryptionUnavailable => SeaweedFSHttpMappings.Problem(
                                503,
                                "encryption-unavailable",
                                "Credential encryption unavailable"),
                            ManagedSecretReferenceRejected => SeaweedFSHttpMappings.Problem(
                                409,
                                "secret-reference-rejected",
                                "Credential reference unavailable"),
                            ManagedSecretChanged => SeaweedFSHttpMappings.Problem(
                                409,
                                "secret-changed",
                                "Credential changed concurrently"),
                            PostgresManagedDatabaseUnavailable => SeaweedFSHttpMappings.Problem(
                                422,
                                "metadata-postgres-unavailable",
                                "Metadata Postgres is unavailable for this tenant"),
                            PostgresManagedDatabaseIneligible => SeaweedFSHttpMappings.Problem(
                                422,
                                "metadata-postgres-ineligible",
                                "Metadata Postgres must be synchronous HA on the same deployment target"),
                            PostgresManagedDatabaseChanged => SeaweedFSHttpMappings.Problem(
                                409,
                                "metadata-postgres-changed",
                                "Metadata Postgres changed concurrently"),
                            PostgresManagedDatabaseProtectionUnavailable => SeaweedFSHttpMappings.Problem(
                                503,
                                "metadata-protection-unavailable",
                                "Metadata credential protection unavailable"),
                            ManagedSecretUnavailable => SeaweedFSHttpMappings.Problem(
                                409,
                                "secret-unavailable",
                                "Credential unavailable"),
                        }))
                .WithName("CreateSeaweedFSService")
                .WithAuditActions(SeaweedFSAudit.Created)
                .Produces<CreateSeaweedFSServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record SeaweedFSRuntimeClassUnsupported;

public union CreateSeaweedFSServiceOutcome(
    SeaweedFSRuntimeClassUnsupported,
    CreateSeaweedFSServiceResponse,
    SeaweedFSServiceNameAlreadyExists,
    DeploymentTargetNewWorkloadAdmissionError,
    ComputeProfileResolutionError,
    StorageProfileResolutionError,
    CreateResourceDeploymentError,
    ResourceRegistrationMutationError,
    QuotaExecutionError,
    ManagedSecretEncryptionUnavailable,
    ManagedSecretReferenceRejected,
    ManagedSecretChanged,
    ManagedSecretUnavailable,
    PostgresManagedDatabaseUnavailable,
    PostgresManagedDatabaseIneligible,
    PostgresManagedDatabaseChanged,
    PostgresManagedDatabaseProtectionUnavailable);

public sealed class CreateSeaweedFSServiceHandler(
    PersistCreatedSeaweedFS persistCreatedSeaweedFS,
    ResolveStorageProfile resolveStorageProfile,
    IQuotaAdmissionExecutor quotaAdmissionExecutor,
    AdmitDeploymentTargetForNewWorkload admitDeploymentTarget,
    ResolveComputeProfile resolveComputeProfile,
    CreateResourceDeployment createResourceDeployment,
    IResourceRegistrar resourceRegistrar,
    PrepareManagedSecret prepareManagedSecret,
    CreateBoundManagedSecret createBoundManagedSecret,
    ClaimPostgresManagedDatabase claimPostgresMetadata,
    AppendTenantAuditRecord appendAuditRecord
) : IMediatorOutcomeHandler<CreateSeaweedFSServiceRequest, CreateSeaweedFSServiceOutcome>
{
    public async Task<CreateSeaweedFSServiceOutcome> HandleAsync(
        CreateSeaweedFSServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var resolved = await ResolvePlacementAsync(request, cancellationToken);
        if (resolved is not SeaweedFSCreatePlacement placement)
            return (CreateSeaweedFSServiceOutcome)resolved.Value;

        var adminSecretId = ObjectId.GenerateNewId().ToString();
        var spec = request.Body.Spec.ToDomain();
        var quotaInput = SeaweedFSQuotaInput.Create(
            spec,
            placement.Compute.Requests.CpuMillis,
            placement.Compute.Requests.MemoryMi);
        var service = SeaweedFSFactory.Create(
            request.TenantId,
            request.Body.Name,
            request.Body.ResourceGroupId,
            spec,
            request.Body.Tags,
            adminSecretId,
            new(quotaInput.CpuMillis, quotaInput.MemoryMi, quotaInput.Instances, quotaInput.StorageGb));

        var preparedResult = await prepareManagedSecret(
            SeaweedFSCredentials.Prepare(
                request.TenantId,
                adminSecretId,
                SeaweedFSCredentials.AdminOwner(service.Id),
                1,
                ManagedSecretSharingPolicy.OwnerOnly),
            cancellationToken);
        if (preparedResult is ManagedSecretEncryptionUnavailable encryptionError)
            return encryptionError;
        var adminSecret = (PreparedManagedSecret)preparedResult.Value;

        return await quotaAdmissionExecutor.ExecuteOutcomeAsync<SeaweedFSQuotaInput, CreateSeaweedFSServiceOutcome>(
            new ExecuteQuotaAdmissionRequest<SeaweedFSQuotaInput, CreateSeaweedFSServiceOutcome>(
                TenantId: request.TenantId,
                ResourceKey: SeaweedFSQuotaResourceKey.Create(service.Id),
                Mutation: new CreateQuotaMutation<SeaweedFSQuotaInput>(quotaInput),
                QuotaError: quotaError => quotaError,
                MutationCallback: (transaction, token) =>
                    PersistAsync(request, service, placement, adminSecret, transaction, token)),
            cancellationToken: cancellationToken);
    }

    /// <summary>Admission, compute and storage are resolved before any write.</summary>
    private async Task<SeaweedFSCreatePlacementResult> ResolvePlacementAsync(
        CreateSeaweedFSServiceRequest request,
        CancellationToken ct)
    {
        var targetResult = await admitDeploymentTarget(
            new DeploymentTargetAdmissionRequest(
                request.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                request.Body.Placement?.IsolationScopeId,
                request.Body.Placement?.DeploymentTargetId,
                DeploymentTargetRequiredCapabilities.None),
            ct);
        if (targetResult is DeploymentTargetNewWorkloadAdmissionError targetError)
            return new CreateSeaweedFSServiceOutcome(targetError);
        var target = (DeploymentTargetLookupDto)targetResult.Value;

        var computeResult = await resolveComputeProfile(
            new ComputeProfileResolutionRequest(
                request.Body.ComputeProfileId,
                target.Id,
                request.TenantId,
                SeaweedFSResourceDeployment.ResourceType),
            ct);
        if (computeResult is ComputeProfileResolutionError computeError)
            return new CreateSeaweedFSServiceOutcome(computeError);
        var compute = (ResolvedComputeProfile)computeResult.Value;
        if (!string.IsNullOrWhiteSpace(compute.RuntimeClassName))
            return new CreateSeaweedFSServiceOutcome(new SeaweedFSRuntimeClassUnsupported());

        var storageResult = await resolveStorageProfile(
            new StorageProfileResolutionRequest(
                request.Body.Spec.Storage.StorageProfileId,
                target.Id,
                request.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                request.Body.Spec.Storage.SizeGb),
            ct);
        if (storageResult is StorageProfileResolutionError storageError)
            return new CreateSeaweedFSServiceOutcome(storageError);
        var storage = (ResolvedStorageProfile)storageResult.Value;

        return new SeaweedFSCreatePlacement(target, compute, storage);
    }

    /// <summary>Registration, deployment, metadata claim, instance and credential commit together.</summary>
    private async Task<QuotaAdmissionTransactionDecision<CreateSeaweedFSServiceOutcome>> PersistAsync(
        CreateSeaweedFSServiceRequest request,
        SeaweedFSService service,
        SeaweedFSCreatePlacement placement,
        PreparedManagedSecret adminSecret,
        QuotaAdmissionTransactionContext<CreateSeaweedFSServiceOutcome> transaction,
        CancellationToken ct)
    {
        var registration = await resourceRegistrar.RegisterAsync(
            new RegisterResourceRequest(
                TenantId: service.TenantId,
                ResourceGroupId: service.ResourceGroupId,
                Resource: new ResourceRegistrationDescriptor(
                    SeaweedFSResourceDeployment.ResourceType,
                    service.Id,
                    service.Name)),
            session: transaction.Session,
            cancellationToken: ct);
        if (registration is ResourceRegistrationMutationError registrationError)
            return transaction.Abort(registrationError);

        var deploymentResult = await createResourceDeployment(
            new CreateResourceDeploymentRequest(
                ObjectId.GenerateNewId().ToString(),
                request.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                service.Id,
                service.ResourceGroupId,
                request.Body.Placement?.IsolationScopeId,
                ToResolvedResourceDeploymentTarget(placement.Target),
                placement.Compute.ToResourceDeploymentConfiguration(),
                new ResourceDeploymentStorageConfiguration(
                    placement.Storage.ProfileId,
                    placement.Storage.ProfileRevision,
                    placement.Storage.StorageClassName),
                ResourcePlacementCapability.SingleTarget,
                FixedReplicas: service.Spec.Mode == SeaweedFSMode.Replicated ? 3 : 1),
            transaction.Session,
            ct);
        if (deploymentResult is CreateResourceDeploymentError deploymentError)
            return transaction.Abort(deploymentError);
        var deployment = (PlacementSummaryDto)deploymentResult.Value;

        if (service.Spec.Metadata is ExistingPostgresSeaweedFSMetadata existing &&
            await ClaimMetadataAsync(service, existing, deployment, transaction.Session, ct) is { } claimRejected)
            return transaction.Abort(claimRejected);

        if (await persistCreatedSeaweedFS(transaction.Session, service, ct) is SeaweedFSServiceNameAlreadyExists
            nameConflict)
            return transaction.Abort(new CreateSeaweedFSServiceOutcome(nameConflict));

        var secretResult = await createBoundManagedSecret(
            new CreateBoundManagedSecretRequest(
                adminSecret,
                service.ResourceGroupId,
                deployment.IsolationScopeId,
                deployment.DeploymentId),
            transaction.Session,
            ct);
        switch (secretResult)
        {
            case ManagedSecretEncryptionUnavailable failure:
                return transaction.Abort(failure);
            case ManagedSecretReferenceRejected failure:
                return transaction.Abort(failure);
            case ManagedSecretChanged failure:
                return transaction.Abort(failure);
            case ManagedSecretUnavailable failure:
                return transaction.Abort(failure);
        }

        await appendAuditRecord(
            SeaweedFSAudit.Record(
                service,
                SeaweedFSAudit.Created,
                SeaweedFSAudit.User(request.User),
                SeaweedFSAudit.CreationChanges(
                    service,
                    placement.Storage.DisplayName,
                    placement.Compute.DisplayName)),
            transaction.Session,
            ct);
        return transaction.Commit(
            new CreateSeaweedFSServiceOutcome(new CreateSeaweedFSServiceResponse(service.Id, deployment)));
    }

    /// <summary>Claims a private database and login on the selected cluster in the create transaction.</summary>
    private async Task<CreateSeaweedFSServiceOutcome?> ClaimMetadataAsync(
        SeaweedFSService service,
        ExistingPostgresSeaweedFSMetadata metadata,
        PlacementSummaryDto deployment,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var claimed = await claimPostgresMetadata(
            new(
                service.TenantId,
                metadata.PostgresId,
                new PostgresManagedDatabaseOwner(SeaweedFSResourceDeployment.ResourceType.Value, service.Id),
                new PostgresManagedDatabasePlacement(
                    service.ResourceGroupId,
                    deployment.IsolationScopeId,
                    deployment.DeploymentTargetId),
                "filer"),
            session,
            ct);
        return claimed switch
        {
            PostgresManagedDatabaseReference reference when reference.PostgresClusterId == metadata.PostgresId => null,
            PostgresManagedDatabaseReference => new PostgresManagedDatabaseChanged(),
            PostgresManagedDatabaseUnavailable unavailable => unavailable,
            PostgresManagedDatabaseIneligible ineligible => ineligible,
            PostgresManagedDatabaseChanged changed => changed,
            PostgresManagedDatabaseProtectionUnavailable protection => protection,
        };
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

public sealed record SeaweedFSCreatePlacement(
    DeploymentTargetLookupDto Target,
    ResolvedComputeProfile Compute,
    ResolvedStorageProfile Storage
);

public union SeaweedFSCreatePlacementResult(
    SeaweedFSCreatePlacement,
    CreateSeaweedFSServiceOutcome);

[RequiresTenantPermission(SeaweedFSPermissions.Write)]
public sealed record CreateSeaweedFSServiceRequest(
    [FromBody] CreateSeaweedFSServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<CreateSeaweedFSServiceOutcome>, ITenantResourceGroupTarget, ITenantMultiResourceOperation
{
    string ITenantResourceGroupTarget.ResourceGroupId => Body?.ResourceGroupId ?? "";

    /// <summary>Existing metadata Postgres claims a database and login on that cluster, which writes the cluster.</summary>
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
        Body?.Spec?.ExistingPostgresId is { } postgresId
            ?
            [
                ResourceTarget.Named(
                    PostgresResourceType.Id.Value,
                    postgresId,
                    ResourceAccess.Write,
                    $"{nameof(Body)}.{nameof(CreateSeaweedFSServiceRequestBody.Spec)}." +
                    $"{nameof(SeaweedFSSpecDto.ExistingPostgresId)}"),
            ]
            : [];
}

public sealed record CreateSeaweedFSServiceRequestBody(
    string Name,
    string ResourceGroupId,
    SeaweedFSSpecDto Spec,
    ImmutableHashSet<string> Tags,
    string? ComputeProfileId = null,
    PlacementRequest? Placement = null
);

public sealed record CreateSeaweedFSServiceResponse(
    string SeaweedFSId,
    PlacementSummaryDto Placement
);

public sealed class CreateSeaweedFSServiceRequestValidator : AbstractValidator<CreateSeaweedFSServiceRequest>
{
    public CreateSeaweedFSServiceRequestValidator()
    {
        RuleFor(x => x.Body).NotNull().SetValidator(new CreateSeaweedFSServiceRequestBodyValidator());
    }
}

public sealed class CreateSeaweedFSServiceRequestBodyValidator : AbstractValidator<CreateSeaweedFSServiceRequestBody>
{
    public CreateSeaweedFSServiceRequestBodyValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty()
            .MaximumLength(30)
            .Matches("^[a-z0-9-]+$")
            .WithMessage("Name must contain only lowercase letters, numbers, and hyphens.");
        RuleFor(x => x.ResourceGroupId).NotEmpty().MongoObjectId("Resource group ID");
        RuleFor(x => x.Spec)
            .NotNull()
            .DependentRules(() =>
            {
                RuleFor(x => x.Spec.Mode).IsInEnum();
                RuleFor(x => x.Spec.ExistingPostgresId)
                    .Must(id => id is null || IsCanonicalObjectId(id))
                    .WithMessage("Postgres cluster ID must be omitted or a MongoDB ObjectId.");
                RuleFor(x => x.Spec.ExistingPostgresId)
                    .Must((body, id) => id is null || body.Spec.Mode == SeaweedFSMode.Replicated)
                    .WithMessage("Existing Postgres metadata requires Replicated mode.");
                RuleFor(x => x.Spec.Storage)
                    .NotNull()
                    .DependentRules(() =>
                    {
                        RuleFor(x => x.Spec.Storage.SizeGb).InclusiveBetween(1, SeaweedFSStorage.MaximumSizeGb);
                        RuleFor(x => x.Spec.Storage.StorageProfileId).MongoObjectId("Storage profile ID");
                    });
            });
        RuleFor(x => x.Tags).NotNull();
        RuleForEach(x => x.Tags).NotEmpty().MaximumLength(30);
        RuleFor(body => body.ComputeProfileId).OptionalMongoObjectId("Compute profile ID");
        When(
            body => body.Placement is not null,
            () =>
            {
                RuleFor(body => body.Placement!.IsolationScopeId).OptionalMongoObjectId("Isolation scope ID");
                RuleFor(body => body.Placement!.DeploymentTargetId).OptionalMongoObjectId("Deployment target ID");
            });
    }

    // The metadata choice is persisted verbatim, so padded or non-canonical IDs are rejected rather than trimmed.
    private static bool IsCanonicalObjectId(string id) =>
        ObjectId.TryParse(id, out var parsed) && string.Equals(parsed.ToString(), id, StringComparison.Ordinal);
}
