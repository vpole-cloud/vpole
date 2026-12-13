// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Encryption;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Application.Auditing;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Credentials;
using Pole.Mediator;

namespace Pole.Features.DeploymentTargets.Application.Endpoints;

public static class RewrapDeploymentTargetCredentialsEndpoint
{
    public static IEndpointRouteBuilder MapRewrapDeploymentTargetCredentialsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/deployment-target-credentials/rewrap",
                async (
                    IMediator mediator, [AsParameters] RewrapDeploymentTargetCredentialsRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        DeploymentTargetCredentialRewrapSummary summary => Results.Ok(summary),
                        DeploymentTargetCredentialRewrapConflict error => DeploymentTargetHttpMappings.Map(error),
                    });
                })
            .WithName("RewrapDeploymentTargetCredentials")
            .WithAuditActions(DeploymentTargetAudit.CredentialsRewrapRequested)
            .RequireAuthorization(Policy.Admin)
            .Produces<DeploymentTargetCredentialRewrapSummary>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }
}

public sealed record RewrapDeploymentTargetCredentialsRequestBody(
    string ProviderId,
    string KeyId,
    int KeyVersion,
    string KeyWrapAlgorithm,
    int KeyWrapAlgorithmVersion
);

public sealed record RewrapDeploymentTargetCredentialsRequest(
    [FromBody] RewrapDeploymentTargetCredentialsRequestBody Body,
    CurrentUser User
) : IMediatorRequest<RewrapDeploymentTargetCredentialsOutcome>, IPlatformOperation;

public union RewrapDeploymentTargetCredentialsOutcome(
    DeploymentTargetCredentialRewrapSummary,
    DeploymentTargetCredentialRewrapConflict);

public sealed class RewrapDeploymentTargetCredentialsHandler(
    RewrapDeploymentTargetCredentials rewrapDeploymentTargetCredentials
) : IMediatorOutcomeHandler<RewrapDeploymentTargetCredentialsRequest, RewrapDeploymentTargetCredentialsOutcome>
{
    public async Task<RewrapDeploymentTargetCredentialsOutcome> HandleAsync(
        RewrapDeploymentTargetCredentialsRequest request,
        CancellationToken cancellationToken = default)
    {
        var rewrapped = await rewrapDeploymentTargetCredentials(
            new EnvelopeEncryptionKeyReference(
                request.Body.ProviderId,
                request.Body.KeyId,
                request.Body.KeyVersion,
                request.Body.KeyWrapAlgorithm,
                request.Body.KeyWrapAlgorithmVersion),
            DeploymentTargetAudit.User(request.User),
            cancellationToken);
        return rewrapped switch
        {
            DeploymentTargetCredentialRewrapSummary summary => summary,
            DeploymentTargetCredentialRewrapConflict error => error,
        };
    }
}

public sealed class RewrapDeploymentTargetCredentialsRequestValidator
    : AbstractValidator<RewrapDeploymentTargetCredentialsRequest>
{
    public RewrapDeploymentTargetCredentialsRequestValidator() => RuleFor(request => request.Body)
        .NotNull()
        .SetValidator(new RewrapDeploymentTargetCredentialsRequestBodyValidator());
}

public sealed class RewrapDeploymentTargetCredentialsRequestBodyValidator
    : AbstractValidator<RewrapDeploymentTargetCredentialsRequestBody>
{
    public RewrapDeploymentTargetCredentialsRequestBodyValidator()
    {
        RuleFor(body => body.ProviderId).NotEmpty().MaximumLength(128);
        RuleFor(body => body.KeyId).NotEmpty().MaximumLength(128);
        RuleFor(body => body.KeyVersion).GreaterThan(0);
        RuleFor(body => body.KeyWrapAlgorithm).NotEmpty().MaximumLength(128);
        RuleFor(body => body.KeyWrapAlgorithmVersion).GreaterThan(0);
    }
}
