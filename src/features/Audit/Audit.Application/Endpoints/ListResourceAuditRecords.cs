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
///     A resource's timeline. The type and ID are query parameters because type IDs contain '/'. An unknown
///     resource, another tenant's resource and a resource in a group the reader may not see all return an empty page.
///     The group is the one each record stored with the resource, so the timeline outlives the resource. Other
///     subjects in hidden groups are returned without ID, name or group.
/// </summary>
[RequiresTenantPermission(AuditPermissions.ResourceRead)]
public sealed record ListResourceAuditRecordsRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] string ResourceType,
    [FromQuery] string ResourceId,
    [FromQuery] string? After,
    [FromQuery] int? PageSize
) : IMediatorRequest<ListResourceAuditRecordsOutcome>, ITenantReadScopedOperation;

public union ListResourceAuditRecordsOutcome(AuditRecordPage);

public sealed class ListResourceAuditRecordsValidator : AbstractValidator<ListResourceAuditRecordsRequest>
{
    public ListResourceAuditRecordsValidator()
    {
        RuleFor(request => request.ResourceType).NotEmpty().MaximumLength(256);
        RuleFor(request => request.ResourceId).NotEmpty().MaximumLength(256);
        RuleFor(request => request.PageSize).Must(AuditQueryParameters.IsPageSize);
        RuleFor(request => request.After).Must(AuditQueryParameters.IsCursor);
    }
}

public sealed class ListResourceAuditRecordsHandler(
    ITenantPermissionEvaluator permissions,
    LoadAuditRecordPage loadPage,
    AuditSettings settings
) : IMediatorOutcomeHandler<ListResourceAuditRecordsRequest, ListResourceAuditRecordsOutcome>
{
    public async Task<ListResourceAuditRecordsOutcome> HandleAsync(
        ListResourceAuditRecordsRequest request,
        CancellationToken ct = default)
    {
        var administrator = permissions.Has(AuditPermissions.AdministratorRecordsRead);
        var scope = permissions.ReadScopeFor(request);
        var page = await loadPage.LoadAsync(
            new AuditRecordPageQuery(
                scope,
                new ResourceTimelineSelection(request.ResourceType, request.ResourceId),
                administrator,
                AuditQueryParameters.Cursor(request.After),
                request.PageSize ?? AuditQueryParameters.DefaultPageSize),
            ct);
        return AuditRecordViews.Page(page, administrator, scope.Groups, settings.RetentionDays);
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
                }))
            .WithName("Audit.ListResourceAuditRecords")
            .Produces<AuditRecordPage>();
        return endpoints;
    }
}
