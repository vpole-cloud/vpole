// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open System.Runtime.CompilerServices
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Pole.ASP.Helpers
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Postgres.Application.Common
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

type ErasePostgresClusterRequest =
    { [<FromRoute>]
      Name: string
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string
      [<FromHeader(Name = ResourceETag.IfMatch)>]
      IfMatch: string }

    member this.ToCommand() : ErasePostgres =
        { TenantId = this.TenantId
          Name = this.Name
          ExpectedVersions = ResourceETag.ParseIfMatch(this.IfMatch) |> Option.ofObj }

type ErasePostgresClusterResponse =
    { Id: string
      Placement: PlacementSummaryDto }

[<AbstractClass; Sealed>]
type ErasePostgresCluster =
    [<Extension>]
    static member MapErasePostgresClusterEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<ErasePostgresCluster>(
                "/{Name}/erase",
                nameof ErasePostgresCluster.Handle,
                EndpointHttpMethod.Post
            )
            .WithName("ErasePostgresCluster")
            .WithDescription(
                "Erases a deleted PostgreSQL database now instead of at the deletion deadline. Nobody can undo it. "
                + "Repeating the request changes nothing. With If-Match, only the version that a read returned as its "
                + "ETag is erased; otherwise the answer is 412."
            )
            .Sends<ErasePostgres>()
            .WithAuditActions(PostgresAudit.ErasureRequested)
            .Produces<ErasePostgresClusterResponse>(StatusCodes.Status202Accepted)
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: ErasePostgresClusterRequest,
            [<FromServices>] mediator: IMediator,
            cancellationToken: System.Threading.CancellationToken
        ) =
        task {
            let! result = mediator.Send(request.ToCommand(), cancellationToken)

            return
                result.ToHttpResult(fun outcome ->
                    match outcome with
                    | PostgresCommandSaved saved ->
                        Results.Accepted(
                            value =
                                { ErasePostgresClusterResponse.Id = saved.ClusterId
                                  Placement = saved.Placement }
                        )
                    | PostgresCommandRefused error -> (PostgresHttpMappings.mapCommandError error).ToHttpResult())
        }
