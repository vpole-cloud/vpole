// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.ResultType;
using Pole.Validation;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

public sealed record SecretDeleted;

public union DeleteSecretOutcome(
    SecretDeleted,
    SecretMissing,
    SecretBindingsRemain,
    SecretReferenceRejected,
    SecretGitOwned);

[RequiresTenantPermission(SecretsPermissions.Delete)]
public sealed record DeleteSecretRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteSecretOutcome>, ITenantResourceByIdOperation<Secret>;

public sealed class DeleteSecretValidator : AbstractValidator<DeleteSecretRequest>
{
    public DeleteSecretValidator()
    {
        RuleFor(x => x.Id).MongoObjectId("Secret ID");
    }
}

public sealed class DeleteSecretHandler(
    DeleteStoredSecret persist
) : IMediatorOutcomeHandler<DeleteSecretRequest, DeleteSecretOutcome>
{
    public async Task<DeleteSecretOutcome> HandleAsync(
        DeleteSecretRequest request,
        CancellationToken cancellationToken = default) => await persist(
            request.TenantId,
            request.Id,
            SecretAudit.User(request.User),
            cancellationToken) switch
        {
            Unit => new SecretDeleted(),
            SecretMissing error => error,
            SecretGitOwned error => error,
            SecretBindingsRemain error => error,
            SecretReferenceRejected error => error,
        };
}

public static class DeleteSecretEndpoint
{
    public static IEndpointRouteBuilder MapDeleteSecretEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] DeleteSecretRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    SecretDeleted => Results.NoContent(),
                    SecretMissing error => MapMissing(error),
                    SecretGitOwned error => MapGitOwned(error),
                    SecretBindingsRemain error => MapBindingsRemain(error),
                    SecretReferenceRejected error => MapReferenceRejected(error),
                }))
            .WithName("DeleteSecret")
            .WithAuditActions(SecretAudit.Deleted)
            .Produces(StatusCodes.Status204NoContent);

        return app;
    }
}
