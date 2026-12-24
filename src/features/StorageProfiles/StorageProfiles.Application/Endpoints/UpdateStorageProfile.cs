// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Application.Auditing;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.StorageProfiles.Application.Validation;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.DeploymentTargets.Contracts.HttpMapping.DeploymentTargetContractHttpMappings;
using static Pole.Features.ResourceDeployments.Contracts.HttpMapping.ResourceDeploymentContractHttpMappings;
using static Pole.Features.StorageProfiles.Application.Common.StorageProfileHttpMappings;

namespace Pole.Features.StorageProfiles.Application.Endpoints;

/// <summary>
///     The complete new policy of a profile. An unknown member is rejected, so a caller cannot believe that it changed
///     a value fixed at creation.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateStorageProfileRequestBody(
    string DisplayName,
    string Description,
    bool IsEnabled,
    bool IsDefault,
    IReadOnlyCollection<StorageProfileTargetMappingRequestBody> TargetMappings,
    IReadOnlyCollection<string> AllowedResourceTypes,
    StorageProfileTenantAccessDto TenantAccess,
    StorageProfileSizeLimitsDto? SizeLimits,
    long Revision
) : StorageProfileMutationRequestBody(
    DisplayName,
    Description,
    IsEnabled,
    IsDefault,
    TargetMappings,
    AllowedResourceTypes,
    TenantAccess,
    SizeLimits);

public sealed record UpdateStorageProfileRequest(
    [FromRoute] string Id,
    [FromBody] UpdateStorageProfileRequestBody Body,
    CurrentUser User
) : IMediatorRequest<UpdateStorageProfileOutcome>, IPlatformOperation;

public union UpdateStorageProfileOutcome(
    StorageProfileDto,
    StorageProfileNotFound,
    StorageProfileRevisionConflict,
    StorageProfileTargetMappingsInvalid,
    StorageProfileTargetsReferenced,
    DeploymentTargetReferenceChangeRejected,
    KubernetesStorageDiscoveryUnavailable);

public sealed class UpdateStorageProfileHandler(
    LoadStorageProfileById loadStorageProfileById,
    ValidateStorageProfileTargetMappings validateTargetMappings,
    PersistUpdatedStorageProfile persistUpdatedStorageProfile,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<UpdateStorageProfileRequest, UpdateStorageProfileOutcome>
{
    public async Task<UpdateStorageProfileOutcome> HandleAsync(
        UpdateStorageProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        var existing = await loadStorageProfileById(request.Id, cancellationToken);
        if (existing is null)
            return new StorageProfileNotFound(request.Id);
        if (existing.Revision != request.Body.Revision)
            return new StorageProfileRevisionConflict(request.Id);

        var targetMappings = request.Body.ToTargetMappings();
        var changedTargetIds = existing.ChangedTargetMappings(targetMappings);
        if (changedTargetIds.Count > 0)
            return StorageProfileTargetMappingsInvalid.Changed(changedTargetIds);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (now < existing.UpdatedAtUtc)
            now = existing.UpdatedAtUtc;
        var updated = request.Body.Reconfigure(existing, targetMappings, now);
        if (updated.Revision == existing.Revision)
            return existing.ToDto();

        var targetValidation = await validateTargetMappings(updated, existing, cancellationToken);
        switch (targetValidation)
        {
            case StorageProfileTargetMappingsInvalid error:
                return error;
            case KubernetesStorageDiscoveryUnavailable error:
                return error;
        }

        var persisted = await persistUpdatedStorageProfile(
            existing,
            updated,
            StorageProfileAudit.User(request.User),
            cancellationToken);
        return persisted switch
        {
            StorageProfile profile => profile.ToDto(),
            StorageProfileRevisionConflict error => error,
            StorageProfileTargetsReferenced error => error,
            DeploymentTargetReferenceChangeRejected error => error,
        };
    }
}

public sealed class UpdateStorageProfileRequestValidator : AbstractValidator<UpdateStorageProfileRequest>
{
    public UpdateStorageProfileRequestValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Storage profile ID");
        RuleFor(request => request.Body).NotNull().SetValidator(new UpdateStorageProfileRequestBodyValidator());
    }
}

public sealed class UpdateStorageProfileRequestBodyValidator
    : StorageProfileMutationRequestBodyValidator<UpdateStorageProfileRequestBody>
{
    public UpdateStorageProfileRequestBodyValidator() => RuleFor(body => body.Revision).GreaterThan(0);
}

public static class UpdateStorageProfileEndpoint
{
    public static IEndpointRouteBuilder MapUpdateStorageProfileEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/profiles/{Id}",
                async (
                    IMediator mediator, [AsParameters] UpdateStorageProfileRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        StorageProfileDto profile => Results.Ok(profile),
                        StorageProfileNotFound error => MapNotFound(error),
                        StorageProfileRevisionConflict error => MapRevisionConflict(error),
                        StorageProfileTargetMappingsInvalid error => MapTargetMappingsInvalid(error),
                        StorageProfileTargetsReferenced error => MapStorageProfileTargetsReferenced(error),
                        DeploymentTargetReferenceChangeRejected error => MapReferenceChangeRejected(error),
                        KubernetesStorageDiscoveryUnavailable error => MapDiscoveryUnavailable(error),
                    });
                })
            .WithName("UpdateStorageProfile")
            .WithAuditActions(StorageProfileAudit.Updated)
            .RequireAuthorization(Policy.Admin)
            .Produces<StorageProfileDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }
}
