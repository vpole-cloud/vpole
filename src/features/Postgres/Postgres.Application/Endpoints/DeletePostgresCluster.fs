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

type DeletePostgresClusterRequest =
    { [<FromRoute>]
      Name: string
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string
      [<FromQuery(Name = "confirmedConnections")>]
      ConfirmedConnections: string
      [<FromHeader(Name = ResourceETag.IfMatch)>]
      IfMatch: string }

    member this.ToCommand() : DeletePostgres =
        { TenantId = this.TenantId
          Name = this.Name
          ExpectedVersions = ResourceETag.ParseIfMatch(this.IfMatch) |> Option.ofObj
          ConfirmedConnections = Option.ofObj this.ConfirmedConnections
          Accepted = None }

type DeletePostgresClusterResponse =
    { Id: string
      Placement: PlacementSummaryDto }

[<AbstractClass; Sealed>]
type DeletePostgresCluster =
    [<Extension>]
    static member MapDeletePostgresClusterEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<DeletePostgresCluster>("/{Name}", nameof DeletePostgresCluster.Handle, EndpointHttpMethod.Delete)
            .WithName("DeletePostgresCluster")
            .WithDescription(
                "Stops a PostgreSQL database and suspends its connections. Its data stays until the deletion deadline, "
                + "and a restore before then opens the connections again. When it has connections, "
                + "confirmedConnections must be the confirmation that GET /postgres/{name}/deletion returned; a missing "
                + "or outdated one is a 409. With If-Match, only the version that a read returned as its ETag is "
                + "deleted; otherwise the answer is 412."
            )
            .Sends<DeletePostgres>()
            .WithAuditActions(PostgresAudit.DeletionRequested)
            .Produces<DeletePostgresClusterResponse>(StatusCodes.Status202Accepted)
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: DeletePostgresClusterRequest,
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
                                { DeletePostgresClusterResponse.Id = saved.ClusterId
                                  Placement = saved.Placement }
                        )
                    | PostgresCommandRefused error -> (PostgresHttpMappings.mapCommandError error).ToHttpResult())
        }
