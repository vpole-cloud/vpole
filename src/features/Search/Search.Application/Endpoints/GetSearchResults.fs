// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Search.Application.Endpoints

open System.Runtime.CompilerServices
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Pole.ASP.Helpers
open Pole.Features.Core.Multitenancy
open Pole.Features.Request
open Pole.Features.Search.Application.Common
open Pole.Features.Search.Application.Queries
open Pole.Mediator

/// Searches only what the caller may read: each type in the groups whose role grants that type's read permission,
/// resolved for every request, so a role change applies to the next search without reindexing.
type GetSearchHandler
    (
        sourceTypes: SearchSourceTypeRegistry,
        searchIndexedDocuments: SearchIndexedDocuments,
        permissions: ITenantPermissionEvaluator
    ) =
    interface IMediatorOutcomeHandler<GetSearchRequest, GetSearchOutcome> with
        member _.HandleAsync(request, cancellationToken) =
            task {
                let query =
                    SearchQuery.ofRequest
                        sourceTypes
                        (fun sourceType -> permissions.ReadScopeFor(sourceType.ReadPermission))
                        request

                let! response = searchIndexedDocuments.Invoke(query, cancellationToken)

                return SearchPage response
            }

[<AbstractClass; Sealed>]
type GetSearchResults =
    [<Extension>]
    static member MapGetSearchEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<GetSearchResults>("/", nameof GetSearchResults.Handle, EndpointHttpMethod.Get)
            .WithName("GetSearch")
            .WithSummary("Searches across all indexed entities.")
            .Produces<PaginatedResponse<SearchHitDto>>(StatusCodes.Status200OK)
        |> ignore

        endpoints

    static member Handle([<AsParameters>] request: GetSearchRequest, [<FromServices>] mediator: IMediator) =
        task {
            let! result = mediator.Send request

            return
                result.ToHttpResult(fun outcome ->
                    match outcome with
                    | SearchPage value -> Results.Ok(value))
        }
