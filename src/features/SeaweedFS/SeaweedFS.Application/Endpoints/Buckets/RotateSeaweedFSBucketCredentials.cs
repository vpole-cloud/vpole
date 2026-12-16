// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Buckets;

public sealed record RotateSeaweedFSBucketCredentialsBody(
    long ExpectedRevision
);

public union RotateSeaweedFSBucketCredentialsOutcome(
    SeaweedFSBucketDto,
    SeaweedFSNotFound,
    SeaweedFSConflict,
    SeaweedFSCredentialFailure);

[RequiresTenantPermission(SeaweedFSPermissions.CredentialsRotate)]
public sealed record RotateSeaweedFSBucketCredentialsRequest(
    [FromRoute] string Id,
    [FromRoute] string BucketId,
    [FromBody] RotateSeaweedFSBucketCredentialsBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<RotateSeaweedFSBucketCredentialsOutcome>, ITenantResourceByIdOperation<SeaweedFSService>;

public sealed class RotateSeaweedFSBucketCredentialsValidator
    : AbstractValidator<RotateSeaweedFSBucketCredentialsRequest>
{
    public RotateSeaweedFSBucketCredentialsValidator()
    {
        RuleFor(x => x.Id).MongoObjectId("SeaweedFS ID");
        RuleFor(x => x.BucketId).MongoObjectId("Bucket ID");
        RuleFor(x => x.Body).NotNull().DependentRules(() => { RuleFor(x => x.Body.ExpectedRevision).GreaterThan(0); });
    }
}

public sealed class RotateSeaweedFSBucketCredentialsHandler(
    SeaweedFSBucketMutations mutations
) : IMediatorOutcomeHandler<RotateSeaweedFSBucketCredentialsRequest, RotateSeaweedFSBucketCredentialsOutcome>
{
    public async Task<RotateSeaweedFSBucketCredentialsOutcome> HandleAsync(
        RotateSeaweedFSBucketCredentialsRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await mutations.RotateCredentialsAsync(
            request.TenantId,
            request.Id,
            request.BucketId,
            request.Body.ExpectedRevision,
            SeaweedFSAudit.User(request.User),
            cancellationToken);
        return result switch
        {
            SeaweedFSBucketDto value => value,
            SeaweedFSNotFound value => value,
            SeaweedFSConflict value => value,
            SeaweedFSCredentialFailure value => value,
        };
    }
}

public static class RotateSeaweedFSBucketCredentialsEndpoint
{
    public static IEndpointRouteBuilder MapRotateSeaweedFSBucketCredentialsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Id}/buckets/{BucketId}/rotate-credentials",
                async (
                    IMediator mediator, [AsParameters] RotateSeaweedFSBucketCredentialsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    SeaweedFSBucketDto value => Results.Ok(value),
                    SeaweedFSNotFound => SeaweedFSHttpMappings.Problem(
                        404,
                        "not-found",
                        "SeaweedFS resource not found"),
                    SeaweedFSConflict error => SeaweedFSHttpMappings.Problem(
                        409,
                        error.Code,
                        "SeaweedFS resource changed or operation unavailable"),
                    SeaweedFSCredentialFailure => SeaweedFSHttpMappings.Problem(
                        503,
                        "credentials-unavailable",
                        "Credential operation unavailable")
                }))
            .WithName("RotateSeaweedFSBucketCredentials")
            .WithAuditActions(SeaweedFSAudit.BucketCredentialsRotated)
            .Produces<SeaweedFSBucketDto>();
        return app;
    }
}
