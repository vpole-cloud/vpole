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
///     A resource's timeline for any tenant member. The type and ID are query parameters because type IDs
///     contain '/'. An unknown resource and another tenant's resource both return an empty page.
/// </summary>
public sealed record ListResourceAuditRecordsRequest(
    [FromTenantHeader] string TenantId,
    CurrentUser User,
    [FromQuery] string ResourceType,
    [FromQuery] string ResourceId,
    [FromQuery] string? After,
    [FromQuery] int? PageSize
) : IMediatorRequest<ListResourceAuditRecordsOutcome>, ITenantReadOperation;

public union ListResourceAuditRecordsOutcome(AuditRecordPage, AuditReadDenied);

public sealed class ListResourceAuditRecordsValidator : AbstractValidator<ListResourceAuditRecordsRequest>
{
    public ListResourceAuditRecordsValidator()
    {
        RuleFor(request => request.ResourceType).NotEmpty().MaximumLength(256);
        RuleFor(request => request.ResourceId).NotEmpty().MaximumLength(256);
        RuleFor(request => request.PageSize).Must(size => size is null or >= 1 and <= 200);
        RuleFor(request => request.After).Must(value => value is null || AuditRecordCursor.TryParse(value, out _));
    }
}

public sealed class ListResourceAuditRecordsHandler(
    LoadTenantMember loadTenantMember,
    LoadAuditRecordPage loadPage
) : IMediatorOutcomeHandler<ListResourceAuditRecordsRequest, ListResourceAuditRecordsOutcome>
{
    public async Task<ListResourceAuditRecordsOutcome> HandleAsync(
        ListResourceAuditRecordsRequest request,
        CancellationToken ct = default)
    {
        var role = await AuditReaders.RoleAsync(loadTenantMember, request.TenantId, request.User.UserId, ct);
        if (role is null)
            return new AuditReadDenied(null);

        AuditRecordCursor? after = null;
        if (request.After is { } encoded)
        {
            if (!AuditRecordCursor.TryParse(encoded, out var parsed))
                throw new InvalidOperationException("An invalid audit cursor passed request validation.");
            after = parsed;
        }

        var page = await loadPage.LoadAsync(
            new AuditRecordPageQuery(
                request.TenantId,
                new ResourceTimelineSelection(request.ResourceType, request.ResourceId),
                AuditReaders.SeesAdministratorRecords(role.Value),
                after,
                request.PageSize ?? 50),
            ct);
        return AuditRecordViews.Page(page);
    }
}

public static class ListResourceAuditRecordsEndpoint
{
    public static IEndpointRouteBuilder MapListResourceAuditRecords(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/resource",
                async (
                    IMediator mediator, [AsParameters] ListResourceAuditRecordsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    AuditRecordPage page => Results.Ok(page),
                    AuditReadDenied denied => AuditHttpMappings.Map(denied, request.TenantId),
                }))
            .WithName("Audit.ListResourceAuditRecords")
            .Produces<AuditRecordPage>();
        return endpoints;
    }
}
