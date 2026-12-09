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
using Pole.Features.Tenants.Contracts;
using Pole.Mediator;

namespace Pole.Features.Audit.Application.Endpoints;

/// <summary>
///     The tenant's audit history for its Admins and Owners. <c>to</c> is exclusive; an actor ID needs an
///     actor type.
/// </summary>
public sealed record ListTenantAuditRecordsRequest(
    [FromTenantHeader] string TenantId,
    CurrentUser User,
    [FromQuery] DateTimeOffset? From,
    [FromQuery] DateTimeOffset? To,
    [FromQuery] AuditActorKind? ActorType,
    [FromQuery] string? ActorId,
    [FromQuery] string? SubjectType,
    [FromQuery] string? After,
    [FromQuery] int? PageSize
) : IMediatorRequest<ListTenantAuditRecordsOutcome>, ITenantReadOperation;

public union ListTenantAuditRecordsOutcome(AuditRecordPage, AuditReadDenied);

public sealed class ListTenantAuditRecordsValidator : AbstractValidator<ListTenantAuditRecordsRequest>
{
    public ListTenantAuditRecordsValidator()
    {
        RuleFor(request => request.PageSize).Must(size => size is null or >= 1 and <= 200);
        RuleFor(request => request.After).Must(value => value is null || AuditRecordCursor.TryParse(value, out _));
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
    LoadTenantMember loadTenantMember,
    LoadAuditRecordPage loadPage
) : IMediatorOutcomeHandler<ListTenantAuditRecordsRequest, ListTenantAuditRecordsOutcome>
{
    public async Task<ListTenantAuditRecordsOutcome> HandleAsync(
        ListTenantAuditRecordsRequest request,
        CancellationToken ct = default)
    {
        var role = await AuditReaders.RoleAsync(loadTenantMember, request.TenantId, request.User.UserId, ct);
        if (role is null)
            return new AuditReadDenied(null);
        if (!AuditReaders.SeesAdministratorRecords(role.Value))
            return new AuditReadDenied(TenantRole.Admin);

        AuditRecordCursor? after = null;
        if (request.After is { } encoded)
        {
            if (!AuditRecordCursor.TryParse(encoded, out var parsed))
                throw new InvalidOperationException("An invalid audit cursor passed request validation.");
            after = parsed;
        }

        var selection = new TenantHistorySelection(
            request.From?.UtcDateTime,
            request.To?.UtcDateTime,
            request.ActorType is { } kind
                ? new AuditActorFilter(kind, string.IsNullOrWhiteSpace(request.ActorId) ? null : request.ActorId)
                : null,
            string.IsNullOrWhiteSpace(request.SubjectType) ? null : request.SubjectType);
        var page = await loadPage.LoadAsync(
            new AuditRecordPageQuery(request.TenantId, selection, true, after, request.PageSize ?? 50),
            ct);
        return AuditRecordViews.Page(page);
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
                    AuditReadDenied denied => AuditHttpMappings.Map(denied, request.TenantId),
                }))
            .WithName("Audit.ListTenantAuditRecords")
            .Produces<AuditRecordPage>();
        return endpoints;
    }
}
