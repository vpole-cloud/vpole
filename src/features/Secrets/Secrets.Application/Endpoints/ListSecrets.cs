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
using Pole.Features.Secrets.Application.Secrets;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Endpoints;

public union ListSecretsOutcome(SecretPage);

public sealed record SecretPage(
    SecretMetadata[] Items,
    string? NextCursor
);

/// <param name="OwnerType">With <paramref name="OwnerId" />, only the credentials that this resource manages.</param>
[RequiresTenantPermission(SecretsPermissions.Read)]
public sealed record ListSecretsRequest(
    [FromQuery] string? OwnerType,
    [FromQuery] string? OwnerId,
    [FromQuery] string? After,
    [FromQuery] int? PageSize,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<ListSecretsOutcome>, ITenantReadScopedOperation;

public sealed class ListSecretsValidator : AbstractValidator<ListSecretsRequest>
{
    public ListSecretsValidator()
    {
        RuleFor(x => x.OwnerType)
            .Must((request, type) => type is null
                ? request.OwnerId is null
                : ResourceTypeId.TryCreate(type, out _) && request.OwnerId is not null)
            .WithMessage("An owner needs a type and an ID.");
        RuleFor(x => x.OwnerId).Must(x => x is null || ObjectId.TryParse(x, out _));
        RuleFor(x => x.After).Must(x => x is null || ObjectId.TryParse(x, out _));
        RuleFor(x => x.PageSize).Must(x => x is null or >= 1 and <= 200);
    }
}

public sealed class ListSecretsHandler(
    LoadSecretPage load,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListSecretsRequest, ListSecretsOutcome>
{
    public async Task<ListSecretsOutcome> HandleAsync(
        ListSecretsRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = await load(
            permissions.ReadScopeFor(request),
            request is { OwnerType: { } type, OwnerId: { } id }
                ? new SecretOwnerIdentity(ResourceTypeId.Create(type), id)
                : null,
            request.After,
            request.PageSize ?? 50,
            cancellationToken);
        var statuses = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(
                TenantId: request.TenantId,
                Kind: "Secret",
                ResourceIds: page.Items.Select(item => item.Id).ToArray()),
            ct: cancellationToken);
        return new SecretPage(
            page.Items
                .Select(item => SecretMetadata.From(item) with
                {
                    GitOps = statuses.GetValueOrDefault(item.Id),
                })
                .ToArray(),
            page.NextCursor);
    }
}

public static class ListSecretsEndpoint
{
    public static IEndpointRouteBuilder MapListSecretsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    IMediator mediator, [AsParameters] ListSecretsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    SecretPage page => Results.Ok(page),
                }))
            .WithName("ListSecrets")
            .Produces<SecretPage>();

        return app;
    }
}
