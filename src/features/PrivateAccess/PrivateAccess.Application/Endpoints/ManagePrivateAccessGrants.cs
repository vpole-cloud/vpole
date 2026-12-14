// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Application.Grants;
using Pole.Mediator;

namespace Pole.Features.PrivateAccess.Application.Endpoints;

[RequiresTenantPermission(PrivateAccessPermissions.GrantsManage)]
public sealed record ManagePrivateAccessGrantsRequest(
    [FromTenantHeader] string TenantId
) : IMediatorRequest<ManagePrivateAccessGrantsOutcome>, ITenantOperation;

public sealed record ManagedPrivateAccessGrantList(
    IReadOnlyList<PrivateAccessGrantDto> Items
);

public union ManagePrivateAccessGrantsOutcome(ManagedPrivateAccessGrantList);

public sealed class ManagePrivateAccessGrantsHandler(
    LoadTenantPrivateAccessGrants loadGrants
) : IMediatorOutcomeHandler<ManagePrivateAccessGrantsRequest, ManagePrivateAccessGrantsOutcome>
{
    public async Task<ManagePrivateAccessGrantsOutcome> HandleAsync(
        ManagePrivateAccessGrantsRequest request,
        CancellationToken cancellationToken = default)
    {
        var grants = await loadGrants(request.TenantId, cancellationToken);
        return new ManagedPrivateAccessGrantList(grants.Select(item => item.ToDto()).ToArray());
    }
}

public sealed class ManagePrivateAccessGrantsValidator : AbstractValidator<ManagePrivateAccessGrantsRequest>;

public static class ManagePrivateAccessGrantsEndpoint
{
    public static IEndpointRouteBuilder MapManagePrivateAccessGrantsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/manage",
                async (
                        IMediator mediator, [AsParameters] ManagePrivateAccessGrantsRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        ManagedPrivateAccessGrantList list => Results.Ok(list.Items),
                    }))
            .WithName("ManagePrivateAccessGrants")
            .Produces<IReadOnlyList<PrivateAccessGrantDto>>();
        return app;
    }
}
