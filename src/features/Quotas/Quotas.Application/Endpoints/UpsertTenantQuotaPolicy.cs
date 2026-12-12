// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Quotas.Application.Auditing;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.Quotas.Application.Policies;
using Pole.Features.Tenants.Contracts;
using Pole.Mediator;

namespace Pole.Features.Quotas.Application.Endpoints;

public static class UpsertTenantQuotaPolicy
{
    public static IEndpointRouteBuilder MapUpsertTenantQuotaPolicyEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{tenantId}/quota",
                async (
                    IMediator mediator, [AsParameters] UpsertTenantQuotaPolicyRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        TenantQuotaPolicyDto policy => Results.Ok(policy),
                        TenantIdentityNotFound missing => TenantNotFound(missing).ToHttpResult(),
                    });
                })
            .WithName("UpsertTenantQuotaPolicy")
            .WithAuditActions(QuotaAudit.Updated)
            .RequireAuthorization(Policy.Admin)
            .Produces<TenantQuotaPolicyDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static HttpProblem TenantNotFound(TenantIdentityNotFound missing) => new(
        (int)HttpStatusCode.NotFound,
        PoleProblemTypeId.FromCode("quotas.tenant-not-found"),
        "Tenant not found",
        "quotas.tenant-not-found",
        extensions: new Dictionary<string, object> { ["tenantId"] = missing.TenantId });
}

public sealed record UpsertTenantQuotaPolicyRequest(
    [FromRoute] string TenantId,
    [FromBody] UpsertTenantQuotaPolicyRequestBody Body,
    CurrentUser User
) : IMediatorRequest<UpsertTenantQuotaPolicyOutcome>, IPlatformTenantOperation;

public union UpsertTenantQuotaPolicyOutcome(TenantQuotaPolicyDto, TenantIdentityNotFound);

public sealed class UpsertTenantQuotaPolicyHandler(
    LoadTenantIdentity loadTenantIdentity,
    PersistTenantQuotaPolicy persistTenantQuotaPolicy,
    QuotaCatalog catalog,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<UpsertTenantQuotaPolicyRequest, UpsertTenantQuotaPolicyOutcome>
{
    public async Task<UpsertTenantQuotaPolicyOutcome> HandleAsync(
        UpsertTenantQuotaPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = await loadTenantIdentity(request.TenantId, cancellationToken);
        if (tenant is TenantIdentityNotFound missing)
            return missing;

        var identity = (TenantIdentitySnapshot)tenant.Value;
        var policy = await persistTenantQuotaPolicy(
            new PersistTenantQuotaPolicyRequest(
                new TenantIdentity(identity.Id, identity.DisplayName),
                request.Body.ToQuotaLimits(catalog),
                timeProvider.GetUtcNow().UtcDateTime,
                QuotaAudit.User(request.User)),
            cancellationToken);
        return policy.ToDto(policy.TenantId, catalog);
    }
}

public sealed class UpsertTenantQuotaPolicyValidator : AbstractValidator<UpsertTenantQuotaPolicyRequest>
{
    public UpsertTenantQuotaPolicyValidator(QuotaCatalog catalog)
    {
        RuleFor(request => request.Body).NotNull();
        RuleFor(request => request.Body)
            .Custom((body, context) =>
            {
                foreach (var (field, messages) in QuotaDtoExtensions.ValidateQuotaLimits(body, catalog))
                foreach (var message in messages)
                    context.AddFailure(field, message);
            });
    }
}
