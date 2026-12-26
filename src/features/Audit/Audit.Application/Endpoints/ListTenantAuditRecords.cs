// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.Features.Audit.Application.Endpoints;

/// <summary>
///     The tenant's audit history. <c>to</c> is exclusive; an actor ID needs an actor type. A tenant-wide view: its
///     Tenant-scoped permission is held only by tenant-wide roles, which see every group.
/// </summary>
[RequiresTenantPermission(AuditPermissions.TenantRead)]
public sealed record ListTenantAuditRecordsRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] DateTimeOffset? From,
    [FromQuery] DateTimeOffset? To,
    [FromQuery] AuditActorKind? ActorType,
    [FromQuery] string? ActorId,
    [FromQuery] string? SubjectType,
    [FromQuery] string? After,
    [FromQuery] int? PageSize
) : IMediatorRequest<ListTenantAuditRecordsOutcome>, ITenantOperation;

public union ListTenantAuditRecordsOutcome(AuditRecordPage);

public sealed class ListTenantAuditRecordsValidator : AbstractValidator<ListTenantAuditRecordsRequest>
{
    public ListTenantAuditRecordsValidator()
    {
        RuleFor(request => request.PageSize).Must(AuditQueryParameters.IsPageSize);
        RuleFor(request => request.After).Must(AuditQueryParameters.IsCursor);
        RuleFor(request => request.To)
            .Must((request, to) => request.From is null || to is null || request.From < to)
            .WithMessage("'to' must be later than 'from'.");
        RuleFor(request => request.ActorType).IsInEnum();
        RuleFor(request => request.ActorId)
            .Must((request, id) => id is null || request.ActorType is not null)
            .WithMessage("'actorId' requires 'actorType'.")
            .MaximumLength(256);
        RuleFor(request => request.SubjectType).MaximumLength(256);
    }
}

public sealed class ListTenantAuditRecordsHandler(
    ITenantPermissionEvaluator permissions,
    LoadAuditRecordPage loadPage,
    AuditSettings settings
) : IMediatorOutcomeHandler<ListTenantAuditRecordsRequest, ListTenantAuditRecordsOutcome>
{
    public async Task<ListTenantAuditRecordsOutcome> HandleAsync(
        ListTenantAuditRecordsRequest request,
        CancellationToken ct = default)
    {
        var administrator = permissions.Has(AuditPermissions.AdministratorRecordsRead);
        var selection = AuditQueryParameters.History(
            request.From,
            request.To,
            request.ActorType,
            request.ActorId,
            request.SubjectType);
        var page = await loadPage.LoadAsync(
            new AuditRecordPageQuery(
                TenantReadScope.AllGroups(request.TenantId),
                selection,
                administrator,
                AuditQueryParameters.Cursor(request.After),
                request.PageSize ?? AuditQueryParameters.DefaultPageSize),
            ct);
        return AuditRecordViews.Page(page, administrator, AllResourceGroups.Instance, settings.RetentionDays);
    }
}

public static class ListTenantAuditRecordsEndpoint
{
    public static IEndpointRouteBuilder MapListTenantAuditRecords(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "",
                async (
                    IMediator mediator, [AsParameters] ListTenantAuditRecordsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    AuditRecordPage page => Results.Ok(page),
                }))
            .WithName("Audit.ListTenantAuditRecords")
            .Produces<AuditRecordPage>();
        return endpoints;
    }
}
