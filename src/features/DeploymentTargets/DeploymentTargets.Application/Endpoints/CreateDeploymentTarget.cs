// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Application.Auditing;
using Pole.Features.DeploymentTargets.Application.Catalog;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Connections;
using Pole.Features.DeploymentTargets.Application.Validation;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.DeploymentTargets.Application.Endpoints;

public sealed record CreateDeploymentTargetRequestBody(
    string TechnicalName,
    string DisplayName,
    bool Enabled,
    bool AcceptsWorkloads,
    DeploymentTargetWorkloadConfigurationRequestBody WorkloadConfiguration,
    DeploymentTargetConnectionRequestBody Connection
);

public sealed record CreateDeploymentTargetRequest(
    [FromBody] CreateDeploymentTargetRequestBody Body,
    CurrentUser User
) : IMediatorRequest<CreateDeploymentTargetOutcome>, IPlatformOperation;

public union CreateDeploymentTargetOutcome(
    DeploymentTargetDto,
    DeploymentTargetTechnicalNameConflict,
    DeploymentTargetConnectionRejected,
    DeploymentTargetPublicBaseDomainConflict,
    DeploymentTargetIdentityConflict);

public sealed class CreateDeploymentTargetHandler(
    PersistCreatedDeploymentTarget persistCreatedDeploymentTarget,
    PrepareDeploymentTargetConnection prepareDeploymentTargetConnection,
    ProbeDeploymentTargetConnection probeDeploymentTargetConnection,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<CreateDeploymentTargetRequest, CreateDeploymentTargetOutcome>
{
    public async Task<CreateDeploymentTargetOutcome> HandleAsync(
        CreateDeploymentTargetRequest request,
        CancellationToken cancellationToken = default)
    {
        var id = ObjectId.GenerateNewId().ToString();
        var preparedResult = await prepareDeploymentTargetConnection(
            id,
            connectionVersion: 1,
            request.Body.Connection.ToInput(),
            cancellationToken);
        if (preparedResult is DeploymentTargetConnectionRejected prepareError)
            return prepareError;
        var prepared = (PreparedDeploymentTargetConnection)preparedResult.Value;

        using (prepared)
        {
            var observation = await probeDeploymentTargetConnection(
                prepared.Candidate,
                prepared.Connection.Version,
                cancellationToken: cancellationToken);
            if (!observation.IsUsable || observation.ClusterIdentity is null)
                return ConnectionValidationFailure(
                    observation.Health.FailureMessage ?? "The Kubernetes connection is not usable.");

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var target = DeploymentTargetFactory.Create(
                request.Body.TechnicalName,
                request.Body.DisplayName,
                observation.ClusterIdentity,
                prepared.Connection,
                observation.Health,
                observation.Capabilities,
                request.Body.WorkloadConfiguration.ToDomain(),
                request.Body.Enabled,
                request.Body.AcceptsWorkloads,
                new DeploymentTargetFactory.CreateOptions(id, now));
            var inserted = await persistCreatedDeploymentTarget(
                target,
                DeploymentTargetAudit.User(request.User),
                cancellationToken);
            if (inserted is DeploymentTarget persisted)
                return persisted.ToDto();

            return (PersistCreatedDeploymentTargetError)inserted.Value switch
            {
                DeploymentTargetPublicBaseDomainConflict conflict => conflict,
                DeploymentTargetIdentityConflict conflict => conflict,
                DeploymentTargetTechnicalNameConflict conflict => conflict,
            };
        }
    }

    private static DeploymentTargetConnectionRejected ConnectionValidationFailure(string safeMessage) => new(
        new Dictionary<string, string[]>
        {
            ["Body.Connection"] = [safeMessage],
        });
}

public sealed class CreateDeploymentTargetRequestValidator : AbstractValidator<CreateDeploymentTargetRequest>
{
    public CreateDeploymentTargetRequestValidator() => RuleFor(request => request.Body)
        .NotNull()
        .SetValidator(new CreateDeploymentTargetRequestBodyValidator());
}

public sealed class CreateDeploymentTargetRequestBodyValidator : AbstractValidator<CreateDeploymentTargetRequestBody>
{
    public CreateDeploymentTargetRequestBodyValidator()
    {
        RuleFor(body => body.TechnicalName).Must(ResourceTechnicalName.IsValid);
        RuleFor(body => body.DisplayName).NotEmpty().MaximumLength(80);
        RuleFor(body => body.AcceptsWorkloads)
            .Equal(false)
            .When(body => !body.Enabled)
            .WithMessage("A disabled deployment target cannot accept workloads.");
        RuleFor(body => body.WorkloadConfiguration)
            .NotNull()
            .SetValidator(new DeploymentTargetWorkloadConfigurationRequestBodyValidator());
        RuleFor(body => body.Connection).NotNull().SetValidator(new DeploymentTargetConnectionRequestBodyValidator());
    }
}

public static class CreateDeploymentTargetEndpoint
{
    public static IEndpointRouteBuilder MapCreateDeploymentTargetEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                    IMediator mediator, [AsParameters] CreateDeploymentTargetRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        DeploymentTargetDto target => Results.Created(
                            $"/api/v1/platform/deployment-targets/{target.Id}",
                            target),
                        DeploymentTargetConnectionRejected error => DeploymentTargetHttpMappings.Map(error),
                        DeploymentTargetPublicBaseDomainConflict error => DeploymentTargetHttpMappings.Map(error),
                        DeploymentTargetIdentityConflict error => DeploymentTargetHttpMappings.Map(error),
                        DeploymentTargetTechnicalNameConflict error => DeploymentTargetHttpMappings.Map(error),
                    });
                })
            .WithName("CreateDeploymentTarget")
            .WithAuditActions(DeploymentTargetAudit.Created)
            .Produces<DeploymentTargetDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        return app;
    }
}
