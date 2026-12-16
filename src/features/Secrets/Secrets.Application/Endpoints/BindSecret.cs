// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.Features.Secrets.Application.SecretHttpMappings;

namespace Pole.Features.Secrets.Application.Endpoints;

public union BindSecretOutcome(
    SecretMetadata,
    SecretMissing,
    SecretBindingLimitReached,
    SecretConsumerAlreadyBound,
    SecretUnknownKeys,
    SecretReferenceRejected);

public sealed record BindSecretBody(
    string ConsumerType,
    string ConsumerId,
    bool AllDeployments,
    string[] DeploymentIds,
    Dictionary<string, string>? KeyMappings = null
);

[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record BindSecretRequest(
    [FromRoute] string Id,
    [FromBody] BindSecretBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<BindSecretOutcome>, ITenantResourceByIdOperation<Secret>, ITenantMultiResourceOperation,
    ITenantStoredTargetsOperation
{
    /// <summary>
    ///     Binding changes the consumer's workload, so it needs write access to the consumer in its group. The target
    ///     uses the canonical type and ID the binding stores.
    /// </summary>
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
    [
        ResourceTarget.Named(
            ResourceTypeId.TryCreate(Body.ConsumerType, out var type) ? type.Value : Body.ConsumerType,
            SecretIdentity.ObjectId(Body.ConsumerId),
            ResourceAccess.Write,
            $"{nameof(Body)}.{nameof(BindSecretBody.ConsumerType)}"),
    ];
}

public sealed class BindSecretValidator : AbstractValidator<BindSecretRequest>
{
    public BindSecretValidator()
    {
        RuleFor(x => x.Id).MongoObjectId("Secret ID");
        RuleFor(x => x.Body).NotNull();
        When(
            x => x.Body is not null,
            () =>
            {
                RuleFor(x => x.Body.ConsumerType).Must(x => ResourceTypeId.TryCreate(x, out _));
                RuleFor(x => x.Body.ConsumerId).MongoObjectId("Consumer ID");
                RuleFor(x => x.Body.DeploymentIds)
                    .NotNull()
                    .Must(ids => ids is not null &&
                        ids.Length <= 256 && ids.All(id => ObjectId.TryParse(id, out _)) &&
                        ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Length);
                RuleFor(x => x.Body)
                    .Must(body => body.DeploymentIds is not null && (body.AllDeployments
                        ? body.DeploymentIds.Length == 0
                        : body.DeploymentIds.Length > 0))
                    .WithMessage("Select all deployments or a non-empty deployment ID list.");
                RuleFor(x => x.Body.KeyMappings)
                    .Must(m => m is null || (m.Count <= 64 &&
                        m.All(x => !string.IsNullOrWhiteSpace(x.Key) && x.Key.Length <= 128 &&
                            !string.IsNullOrWhiteSpace(x.Value) && x.Value.Length <= 128) &&
                        m.Values.Distinct().Count() == m.Count));
            });
    }
}

public sealed class BindSecretHandler(
    PersistSecretBinding persist
) : IMediatorOutcomeHandler<BindSecretRequest, BindSecretOutcome>
{
    public async Task<BindSecretOutcome>
        HandleAsync(BindSecretRequest request, CancellationToken cancellationToken = default) => await persist(
            request.TenantId,
            request.Id,
            SecretBinding.Create(
                ObjectId.GenerateNewId().ToString(),
                request.Body.ConsumerType,
                request.Body.ConsumerId,
                request.Body.AllDeployments
                    ? new AllSecretDeployments()
                    : new SelectedSecretDeployments(request.Body.DeploymentIds.ToImmutableArray()),
                request.Body.KeyMappings ?? []),
            SecretAudit.User(request.User),
            cancellationToken) switch
        {
            Secret secret => SecretMetadata.From(secret),
            SecretMissing error => error,
            SecretBindingLimitReached error => error,
            SecretConsumerAlreadyBound error => error,
            SecretUnknownKeys error => error,
            SecretReferenceRejected error => error,
        };
}

public static class BindSecretEndpoint
{
    public static IEndpointRouteBuilder MapBindSecretEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Id}/bindings",
                async (
                    IMediator mediator, [AsParameters] BindSecretRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    SecretMetadata metadata => Results.Ok(metadata),
                    SecretMissing error => MapMissing(error),
                    SecretBindingLimitReached error => MapBindingLimitReached(error),
                    SecretConsumerAlreadyBound error => MapConsumerAlreadyBound(error),
                    SecretUnknownKeys error => MapUnknownKeys(error),
                    SecretReferenceRejected error => MapReferenceRejected(error),
                }))
            .WithName("BindSecret")
            .WithAuditActions(SecretAudit.Bound)
            .Produces<SecretMetadata>();

        return app;
    }
}
