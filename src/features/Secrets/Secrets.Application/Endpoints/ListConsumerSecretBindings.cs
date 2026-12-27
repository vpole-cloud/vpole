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
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Projections;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Endpoints;

/// <summary>One binding of the consumer, with its Secret. Values are never part of it.</summary>
/// <param name="Projections">The state of the Secret in each deployment of the consumer.</param>
public sealed record ConsumerSecretBinding(
    SecretMetadata Secret,
    SecretBindingDto Binding,
    SecretProjectionStatusDto[] Projections
);

/// <param name="NextCursor">The value of <c>after</c> for the next page, or null on the last one.</param>
public sealed record ConsumerSecretBindingPage(
    ConsumerSecretBinding[] Items,
    string? NextCursor
);

public union ListConsumerSecretBindingsOutcome(ConsumerSecretBindingPage);

/// <summary>
///     Lists the Secrets that one resource may use. A binding is admitted only within the group of its Secret, so the
///     Secrets are in the group of the consumer. The caller needs to read both there, and a consumer that the caller may
///     not see is reported like one that does not exist.
/// </summary>
[RequiresTenantPermission(SecretsPermissions.Read)]
public sealed record ListConsumerSecretBindingsRequest(
    [FromQuery] string ConsumerType,
    [FromQuery] string ConsumerId,
    [FromQuery] string? After,
    [FromQuery] int? PageSize,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<ListConsumerSecretBindingsOutcome>, ITenantNamedResourceOperation, ITenantMultiResourceOperation
{
    private const string TypeField = "consumerType";

    string ITenantNamedResourceOperation.ResourceType => ConsumerType ?? "";

    string ITenantNamedResourceOperation.ResourceId => ConsumerId ?? "";

    string ITenantNamedResourceOperation.ResourceTypeField => TypeField;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
    [
        ResourceTarget.Named(ConsumerType ?? "", ConsumerId ?? "", ResourceAccess.Read, TypeField),
    ];
}

public sealed class ListConsumerSecretBindingsValidator : AbstractValidator<ListConsumerSecretBindingsRequest>
{
    public ListConsumerSecretBindingsValidator()
    {
        RuleFor(x => x.ConsumerType).Must(x => ResourceTypeId.TryCreate(x, out _));
        RuleFor(x => x.ConsumerId).MongoObjectId("Consumer ID");
        RuleFor(x => x.After).Must(x => x is null || ObjectId.TryParse(x, out _));
        RuleFor(x => x.PageSize).Must(x => x is null or >= 1 and <= 200);
    }
}

public sealed class ListConsumerSecretBindingsHandler(
    LoadConsumerSecretPage loadSecrets,
    LoadBindingProjections loadProjections,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListConsumerSecretBindingsRequest, ListConsumerSecretBindingsOutcome>
{
    public async Task<ListConsumerSecretBindingsOutcome> HandleAsync(
        ListConsumerSecretBindingsRequest request,
        CancellationToken cancellationToken = default)
    {
        var consumer = new SecretConsumerIdentity(
            ResourceTypeId.Create(request.ConsumerType).Value,
            SecretIdentity.ObjectId(request.ConsumerId));
        var page = await loadSecrets(
            permissions.ReadScopeFor(SecretsPermissions.Read),
            consumer,
            request.After,
            request.PageSize ?? 50,
            cancellationToken);
        // The document of a Secret also holds the bindings of its other consumers.
        var bound = page.Items
            .SelectMany(secret => secret.Bindings
                .Where(binding => binding.Consumer == consumer)
                .Select(binding => (Secret: secret, Binding: binding)))
            .ToArray();
        var secretIds = page.Items.Select(secret => secret.Id).ToArray();
        var bindingIds = bound.Select(item => item.Binding.Id).ToArray();
        var projections = (await loadProjections(request.TenantId, secretIds, bindingIds, cancellationToken)).ToLookup(
            projection => projection.BindingId,
            StringComparer.Ordinal);
        var secretStatuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(request.TenantId, "Secret", secretIds),
            ct: cancellationToken);
        var bindingStatuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(request.TenantId, "SecretBinding", bindingIds),
            ct: cancellationToken);
        return new ConsumerSecretBindingPage(
            bound.Select(item => new ConsumerSecretBinding(
                    SecretMetadata.From(item.Secret) with
                    {
                        GitOps = secretStatuses.GetValueOrDefault(item.Secret.Id),
                    },
                    SecretBindingDto.From(item.Binding) with
                    {
                        GitOps = bindingStatuses.GetValueOrDefault(item.Binding.Id),
                    },
                    projections[item.Binding.Id].Select(SecretProjectionStatusDto.From).ToArray()))
                .ToArray(),
            page.NextCursor);
    }
}

public static class ListConsumerSecretBindingsEndpoint
{
    public static IEndpointRouteBuilder MapListConsumerSecretBindingsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    IMediator mediator, [AsParameters] ListConsumerSecretBindingsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    ConsumerSecretBindingPage page => Results.Ok(page),
                }))
            .WithName("ListConsumerSecretBindings")
            .WithSummary("Lists the Secrets that one resource may use.")
            .Produces<ConsumerSecretBindingPage>();

        return app;
    }
}
