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
///     The platform audit history. The route group requires a platform administrator and has no tenant
///     context. <c>to</c> is exclusive; an actor ID needs an actor type.
/// </summary>
public sealed record ListPlatformAuditRecordsRequest(
    [FromQuery] DateTimeOffset? From,
    [FromQuery] DateTimeOffset? To,
    [FromQuery] AuditActorKind? ActorType,
    [FromQuery] string? ActorId,
    [FromQuery] string? SubjectType,
    [FromQuery] string? After,
    [FromQuery] int? PageSize
) : IMediatorRequest<ListPlatformAuditRecordsOutcome>, IPlatformOperation;

public union ListPlatformAuditRecordsOutcome(PlatformAuditRecordPage);

public sealed class ListPlatformAuditRecordsValidator : AbstractValidator<ListPlatformAuditRecordsRequest>
{
    public ListPlatformAuditRecordsValidator()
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

public sealed class ListPlatformAuditRecordsHandler(
    LoadPlatformAuditRecordPage loadPage,
    AuditSettings settings
) : IMediatorOutcomeHandler<ListPlatformAuditRecordsRequest, ListPlatformAuditRecordsOutcome>
{
    public async Task<ListPlatformAuditRecordsOutcome> HandleAsync(
        ListPlatformAuditRecordsRequest request,
        CancellationToken ct = default)
    {
        var page = await loadPage.LoadAsync(
            new PlatformAuditRecordPageQuery(
                AuditQueryParameters.History(
                    request.From,
                    request.To,
                    request.ActorType,
                    request.ActorId,
                    request.SubjectType),
                AuditQueryParameters.Cursor(request.After),
                request.PageSize ?? AuditQueryParameters.DefaultPageSize),
            ct);
        return AuditRecordViews.Page(page, settings.RetentionDays);
    }
}

public static class ListPlatformAuditRecordsEndpoint
{
    public static IEndpointRouteBuilder MapListPlatformAuditRecords(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "",
                async (
                    IMediator mediator, [AsParameters] ListPlatformAuditRecordsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    PlatformAuditRecordPage page => Results.Ok(page),
                }))
            .WithName("Audit.ListPlatformAuditRecords")
            .Produces<PlatformAuditRecordPage>();
        return endpoints;
    }
}
