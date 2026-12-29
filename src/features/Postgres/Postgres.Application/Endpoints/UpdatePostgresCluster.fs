// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open System.Runtime.CompilerServices
open System.Text.Json.Serialization
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Pole.ASP.Helpers
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

[<CLIMutable; JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)>]
type UpdatePostgresClusterPlacement = { ComputeProfile: string option }

[<CLIMutable; JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)>]
type UpdatePostgresClusterStorage = { SizeGb: int option }

/// The body has the shape of a PostgresCluster declaration, without what is fixed after creation. A value that is left
/// out stays as it is, and an unknown field is refused, because an accepted one would look like a change. Without
/// CLIMutable, the API description would call every value required.
[<CLIMutable; JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)>]
type UpdatePostgresClusterRequestBody =
    { Instances: int option
      ReplicationMode: PostgresReplicationMode option
      Placement: UpdatePostgresClusterPlacement option
      Storage: UpdatePostgresClusterStorage option }

type UpdatePostgresClusterRequest =
    { [<FromRoute>]
      Name: string
      [<FromBody>]
      Body: UpdatePostgresClusterRequestBody
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string
      [<FromHeader(Name = ResourceETag.IfMatch)>]
      IfMatch: string }

    member this.ToCommand() : ConfigurePostgres =
        { TenantId = this.TenantId
          Name = this.Name
          Instances = this.Body.Instances
          StorageSizeGb = this.Body.Storage |> Option.bind _.SizeGb
          ReplicationMode = this.Body.ReplicationMode
          ComputeProfile = this.Body.Placement |> Option.bind _.ComputeProfile
          ExpectedVersions = ResourceETag.ParseIfMatch(this.IfMatch) |> Option.ofObj
          Accepted = None }

type UpdatePostgresClusterResponse =
    { Id: string
      Placement: PlacementSummaryDto }

[<AbstractClass; Sealed>]
type UpdatePostgresCluster =
    [<Extension>]
    static member MapUpdatePostgresClusterEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<UpdatePostgresCluster>("/{Name}", nameof UpdatePostgresCluster.Handle, EndpointHttpMethod.Put)
            .WithName("UpdatePostgresCluster")
            .WithDescription(
                "Changes a PostgreSQL database by its name. With If-Match, only the version that a read returned as its "
                + "ETag is changed; otherwise the answer is 412."
            )
            .Sends<ConfigurePostgres>()
            .WithAuditActions(PostgresAudit.Updated)
            .Produces<UpdatePostgresClusterResponse>(StatusCodes.Status202Accepted)
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: UpdatePostgresClusterRequest,
            [<FromServices>] mediator: IMediator,
            cancellationToken: System.Threading.CancellationToken
        ) =
        task {
            // ASP.NET does not see that an F# record is required, and passes null for a missing body.
            if isNull (box request.Body) then
                return Results.Problem(statusCode = StatusCodes.Status400BadRequest, title = "The request needs a body.")
            else
                let! result = mediator.Send(request.ToCommand(), cancellationToken)

                return
                    result.ToHttpResult(fun outcome ->
                        match outcome with
                        | PostgresCommandSaved saved ->
                            Results.Accepted(
                                value =
                                    { UpdatePostgresClusterResponse.Id = saved.ClusterId
                                      Placement = saved.Placement }
                            )
                        | PostgresCommandRefused error -> (PostgresHttpMappings.mapCommandError error).ToHttpResult())
        }
