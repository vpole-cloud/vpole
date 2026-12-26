// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.Features.Audit.Application.Endpoints;

/// <summary>
///     The people of the platform audit history, for its filter by person. The route group requires a platform
///     administrator, who reads the same emails in the records. It is not a list of all users.
/// </summary>
public sealed record ListPlatformAuditPeopleRequest
    : IMediatorRequest<ListPlatformAuditPeopleOutcome>, IPlatformOperation;

public union ListPlatformAuditPeopleOutcome(PlatformAuditPeople);

public sealed class ListPlatformAuditPeopleHandler(
    LoadPlatformAuditPeople loadPeople
) : IMediatorOutcomeHandler<ListPlatformAuditPeopleRequest, ListPlatformAuditPeopleOutcome>
{
    public async Task<ListPlatformAuditPeopleOutcome> HandleAsync(
        ListPlatformAuditPeopleRequest request,
        CancellationToken ct = default) => await loadPeople.LoadAsync(ct);
}

public static class ListPlatformAuditPeopleEndpoint
{
    public static IEndpointRouteBuilder MapListPlatformAuditPeople(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/people",
                async (IMediator mediator, CancellationToken ct) =>
                    (await mediator.Send(new ListPlatformAuditPeopleRequest(), ct)).ToHttpResult(outcome =>
                        outcome switch
                        {
                            PlatformAuditPeople people => Results.Ok(people),
                        }))
            .WithName("Audit.ListPlatformAuditPeople")
            .Produces<PlatformAuditPeople>();
        return endpoints;
    }
}
