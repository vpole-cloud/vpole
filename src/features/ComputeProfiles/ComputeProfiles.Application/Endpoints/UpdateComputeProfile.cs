// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Application.Auditing;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Validation;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.ComputeProfiles.Application.Common.ComputeProfileHttpMappings;
using static Pole.Features.ComputeProfiles.Contracts.HttpMapping.ComputeProfileContractHttpMappings;
using static Pole.Features.DeploymentTargets.Contracts.HttpMapping.DeploymentTargetContractHttpMappings;
using static Pole.Features.ResourceDeployments.Contracts.HttpMapping.ResourceDeploymentContractHttpMappings;

namespace Pole.Features.ComputeProfiles.Application.Endpoints;

/// <summary>
///     The complete new policy of a profile. An unknown member is rejected, so a caller cannot believe that it changed
///     a value fixed at creation.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateComputeProfileRequestBody(
    string DisplayName,
    string Description,
    IReadOnlyCollection<string> AllowedResourceTypes,
    ComputeProfileTenantAccessRequestBody TenantAccess,
    IReadOnlyCollection<ComputeProfileTargetMappingRequestBody> TargetMappings,
    bool IsEnabled,
    bool IsDefault,
    long Revision
) : ComputeProfileMutationRequestBody(
    DisplayName,
    Description,
    AllowedResourceTypes,
    TenantAccess,
    TargetMappings,
    IsEnabled,
    IsDefault);

public sealed record UpdateComputeProfileRequest(
    [FromRoute(Name = "computeProfileId")] string ComputeProfileId,
    [FromBody] UpdateComputeProfileRequestBody Body,
    CurrentUser User
) : IMediatorRequest<UpdateComputeProfileOutcome>, IPlatformOperation;

public union UpdateComputeProfileOutcome(
    ComputeProfileDto,
    ComputeProfileNotFound,
    ComputeProfileRevisionConflict,
    SelectedComputeProfileTenantsNotFound,
    ComputeProfileTargetMappingsInvalid,
    DefaultComputeProfileCannotBeDemoted,
    ComputeProfileTargetsReferenced,
    DeploymentTargetReferenceChangeRejected);

public sealed class UpdateComputeProfileHandler(
    LoadComputeProfileById loadComputeProfileById,
    ValidateComputeProfileTenantAccess validateTenantAccess,
    ValidateComputeProfileTargetMappings validateTargetMappings,
    PersistUpdatedComputeProfile persistUpdatedComputeProfile,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<UpdateComputeProfileRequest, UpdateComputeProfileOutcome>
{
    public async Task<UpdateComputeProfileOutcome> HandleAsync(
        UpdateComputeProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        var current = await loadComputeProfileById(request.ComputeProfileId, cancellationToken);
        if (current is null)
            return new ComputeProfileNotFound(request.ComputeProfileId);
        if (current.Revision != request.Body.Revision)
            return new ComputeProfileRevisionConflict(request.ComputeProfileId);

        var targetMappings = request.Body.ToTargetMappings();
        var changedTargetIds = current.ChangedTargetMappings(targetMappings);
        if (changedTargetIds.Count > 0)
            return ComputeProfileTargetMappingsInvalid.Changed(changedTargetIds);

        var updatedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        if (updatedAtUtc < current.UpdatedAtUtc)
            updatedAtUtc = current.UpdatedAtUtc;
        var replacement = request.Body.Reconfigure(current, targetMappings, updatedAtUtc);
        if (replacement.Revision == current.Revision)
            return current.ToDto();

        var tenantValidation = await validateTenantAccess(replacement.TenantAccess, cancellationToken);
        if (tenantValidation is SelectedComputeProfileTenantsNotFound tenantError)
            return tenantError;
        var targetValidation = await validateTargetMappings(replacement, current, cancellationToken);
        if (targetValidation is ComputeProfileTargetMappingsInvalid targetError)
            return targetError;

        var persisted = await persistUpdatedComputeProfile(
            current,
            replacement,
            ComputeProfileAudit.User(request.User),
            cancellationToken);
        return persisted switch
        {
            ComputeProfile profile => profile.ToDto(),
            ComputeProfileRevisionConflict error => error,
            DefaultComputeProfileCannotBeDemoted error => error,
            ComputeProfileTargetsReferenced error => error,
            DeploymentTargetReferenceChangeRejected error => error,
        };
    }
}

public sealed class UpdateComputeProfileRequestValidator : AbstractValidator<UpdateComputeProfileRequest>
{
    public UpdateComputeProfileRequestValidator()
    {
        RuleFor(request => request.ComputeProfileId).MongoObjectId("Compute profile ID");
        RuleFor(request => request.Body).NotNull().SetValidator(new UpdateComputeProfileRequestBodyValidator());
    }
}

public sealed class UpdateComputeProfileRequestBodyValidator
    : ComputeProfileMutationRequestBodyValidator<UpdateComputeProfileRequestBody>
{
    public UpdateComputeProfileRequestBodyValidator() => RuleFor(body => body.Revision).GreaterThan(0);
}

public static class UpdateComputeProfileEndpoint
{
    public static IEndpointRouteBuilder MapUpdateComputeProfileEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{computeProfileId}",
                async (
                    IMediator mediator, [AsParameters] UpdateComputeProfileRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        ComputeProfileDto profile => Results.Ok(profile),
                        ComputeProfileNotFound error => MapNotFound(error),
                        ComputeProfileRevisionConflict error => MapRevisionConflict(error),
                        SelectedComputeProfileTenantsNotFound error => MapSelectedTenantsNotFound(error),
                        ComputeProfileTargetMappingsInvalid error => MapTargetMappingsInvalid(error),
                        DefaultComputeProfileCannotBeDemoted error => MapDefaultDemotionRejected(error),
                        ComputeProfileTargetsReferenced error => MapComputeProfileTargetsReferenced(error),
                        DeploymentTargetReferenceChangeRejected error => MapReferenceChangeRejected(error),
                    });
                })
            .WithName("UpdateComputeProfile")
            .WithAuditActions(ComputeProfileAudit.Updated)
            .Produces<ComputeProfileDto>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        return app;
    }
}
