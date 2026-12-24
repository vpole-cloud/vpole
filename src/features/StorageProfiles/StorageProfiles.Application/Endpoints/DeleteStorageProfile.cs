// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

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
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.DeploymentTargets.Contracts.HttpMapping.DeploymentTargetContractHttpMappings;
using static Pole.Features.ResourceDeployments.Contracts.HttpMapping.ResourceDeploymentContractHttpMappings;
using static Pole.Features.StorageProfiles.Application.Common.StorageProfileHttpMappings;

namespace Pole.Features.StorageProfiles.Application.Endpoints;

public sealed record DeleteStorageProfileRequest(
    [FromRoute] string Id,
    [FromQuery] long Revision,
    CurrentUser User
) : IMediatorRequest<DeleteStorageProfileOutcome>, IPlatformOperation;

public union DeleteStorageProfileOutcome(
    StorageProfileDeleted,
    StorageProfileNotFound,
    StorageProfileRevisionConflict,
    DefaultStorageProfileCannotBeDeleted,
    StorageProfileReferencedByResourceDeployment,
    DeploymentTargetReferenceChangeRejected);

public sealed class DeleteStorageProfileHandler(
    DeleteStorageProfile deleteStorageProfile
) : IMediatorOutcomeHandler<DeleteStorageProfileRequest, DeleteStorageProfileOutcome>
{
    public Task<DeleteStorageProfileOutcome> HandleAsync(
        DeleteStorageProfileRequest request,
        CancellationToken cancellationToken = default) => deleteStorageProfile(
        request.Id,
        request.Revision,
        StorageProfileAudit.User(request.User),
        cancellationToken);
}

public sealed class DeleteStorageProfileRequestValidator : AbstractValidator<DeleteStorageProfileRequest>
{
    public DeleteStorageProfileRequestValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Storage profile ID");
        RuleFor(request => request.Revision).GreaterThan(0);
    }
}

public static class DeleteStorageProfileEndpoint
{
    public static IEndpointRouteBuilder MapDeleteStorageProfileEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/profiles/{Id}",
                async (
                    IMediator mediator, [AsParameters] DeleteStorageProfileRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        StorageProfileDeleted => Results.NoContent(),
                        StorageProfileNotFound error => MapNotFound(error),
                        StorageProfileRevisionConflict error => MapRevisionConflict(error),
                        DefaultStorageProfileCannotBeDeleted error => MapDefaultDeletionRejected(error),
                        StorageProfileReferencedByResourceDeployment error => MapStorageProfileReferenced(error),
                        DeploymentTargetReferenceChangeRejected error => MapReferenceChangeRejected(error),
                    });
                })
            .WithName("DeleteStorageProfile")
            .WithAuditActions(StorageProfileAudit.Deleted)
            .RequireAuthorization(Policy.Admin)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
