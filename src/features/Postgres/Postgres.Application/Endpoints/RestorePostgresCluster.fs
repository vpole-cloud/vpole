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
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

type RestorePostgresClusterRequest =
    { [<FromRoute>]
      Name: string
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string
      [<FromHeader(Name = ResourceETag.IfMatch)>]
      IfMatch: string }

    member this.ToCommand() : RestorePostgres =
        { TenantId = this.TenantId
          Name = this.Name
          ExpectedVersions = ResourceETag.ParseIfMatch(this.IfMatch) |> Option.ofObj }

type RestorePostgresClusterResponse =
    { Id: string
      Placement: PlacementSummaryDto
      LostConnections: LostResourceConnections }

[<AbstractClass; Sealed>]
type RestorePostgresCluster =
    [<Extension>]
    static member MapRestorePostgresClusterEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<RestorePostgresCluster>(
                "/{Name}/restore",
                nameof RestorePostgresCluster.Handle,
                EndpointHttpMethod.Post
            )
            .WithName("RestorePostgresCluster")
            .WithDescription(
                "Restores a deleted PostgreSQL database with its connections by its name, until its deletion deadline. "
                + "lostConnections names those that cannot come back, because the endpoint that they used no longer "
                + "exists; connections of resource groups that the caller cannot read are only counted. With If-Match, "
                + "only the version that a read returned as its ETag is restored; otherwise the answer is 412."
            )
            .Sends<RestorePostgres>()
            .WithAuditActions(PostgresAudit.Restored, ResourceConnectionAuditActions.DeletionRequested)
            .Produces<RestorePostgresClusterResponse>(StatusCodes.Status202Accepted)
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: RestorePostgresClusterRequest,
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
                                { RestorePostgresClusterResponse.Id = saved.ClusterId
                                  Placement = saved.Placement
                                  LostConnections = saved.LostConnections.Value }
                        )
                    | PostgresCommandRefused error -> (PostgresHttpMappings.mapCommandError error).ToHttpResult())
        }
