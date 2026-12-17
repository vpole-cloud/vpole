// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Application.Configurations;
using Pole.Features.SourceBuilds.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.SourceBuilds.Application.Common.SourceBuildHttpMappings;

namespace Pole.Features.SourceBuilds.Application.Endpoints.Configurations;

[RequiresTenantPermission(SourceBuildsPermissions.Delete)]
public sealed record DeleteSourceBuildConfigurationRequest(
    [FromRoute] string ConfigurationId,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteSourceBuildConfigurationOutcome>, ITenantResourceOperation<SourceBuildConfiguration>
{
    string ITenantResourceOperation<SourceBuildConfiguration>.ResourceId => ConfigurationId;
}

public sealed record SourceBuildConfigurationDeleted(
    string ConfigurationId
);

public union DeleteSourceBuildConfigurationOutcome(
    SourceBuildConfigurationDeleted,
    SourceBuildConfigurationNotFound,
    SourceBuildConfigurationHasActiveJobs,
    SourceBuildConfigurationInUse,
    SourceBuildConfigurationGitOwned);

public sealed class DeleteSourceBuildConfigurationHandler(
    DeleteSourceBuildConfiguration deleteSourceBuildConfiguration
) : IMediatorOutcomeHandler<DeleteSourceBuildConfigurationRequest, DeleteSourceBuildConfigurationOutcome>
{
    public async Task<DeleteSourceBuildConfigurationOutcome> HandleAsync(
        DeleteSourceBuildConfigurationRequest request,
        CancellationToken cancellationToken = default)
    {
        var deleted = await deleteSourceBuildConfiguration(
            request.TenantId,
            request.ConfigurationId,
            SourceBuildAudit.User(request.User),
            cancellationToken);
        return deleted switch
        {
            SourceBuildConfigurationRemovalRecorded => new SourceBuildConfigurationDeleted(request.ConfigurationId),
            SourceBuildConfigurationNotFound error => error,
            SourceBuildConfigurationHasActiveJobs error => error,
            SourceBuildConfigurationInUse error => error,
            SourceBuildConfigurationGitOwned error => error,
        };
    }
}

public sealed class DeleteSourceBuildConfigurationRequestValidator
    : AbstractValidator<DeleteSourceBuildConfigurationRequest>
{
    public DeleteSourceBuildConfigurationRequestValidator() =>
        RuleFor(item => item.ConfigurationId).MongoObjectId("Source build configuration ID");
}

public static class DeleteSourceBuildConfigurationEndpoint
{
    public static IEndpointRouteBuilder MapDeleteSourceBuildConfigurationEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{ConfigurationId}",
                async (
                    IMediator mediator, [AsParameters] DeleteSourceBuildConfigurationRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        SourceBuildConfigurationDeleted => Results.NoContent(),
                        SourceBuildConfigurationNotFound error => MapConfigurationNotFound(error),
                        SourceBuildConfigurationGitOwned error => MapConfigurationGitOwned(error),
                        SourceBuildConfigurationInUse error => MapConfigurationInUse(error),
                        SourceBuildConfigurationHasActiveJobs error => MapConfigurationHasActiveJobs(error),
                    });
                })
            .WithName("DeleteSourceBuildConfiguration")
            .WithAuditActions(SourceBuildAudit.Deleted)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
