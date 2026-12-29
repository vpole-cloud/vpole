// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open System.ComponentModel.DataAnnotations
open System.Runtime.CompilerServices
open System.Text.Json.Serialization
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Pole.ASP.Helpers
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

[<CLIMutable; JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)>]
type CreatePostgresClusterPlacement =
    { IsolationScope: string option
      ComputeProfile: string option }

[<CLIMutable; JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)>]
type CreatePostgresClusterStorage =
    { SizeGb: int option
      [<Required>]
      Profile: string }

/// The body has the shape of a PostgresCluster declaration and, like it, refers to resources by name. Only a user gives
/// the password itself: a declaration names a Secret. Required describes the API; the command checks the values.
[<CLIMutable; JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)>]
type CreatePostgresClusterRequestBody =
    { [<Required>]
      Name: string
      [<Required>]
      ResourceGroup: string
      [<Required>]
      Version: int
      Instances: int option
      ReplicationMode: PostgresReplicationMode option
      [<Required>]
      Storage: CreatePostgresClusterStorage
      Placement: CreatePostgresClusterPlacement option
      [<Required>]
      Password: string }

    override _.ToString() =
        "CreatePostgresClusterRequestBody([REDACTED])"

type CreatePostgresClusterRequest =
    { [<FromBody>]
      Body: CreatePostgresClusterRequestBody
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string }

    /// F# prints a nested record by its fields and ignores the text that the body gives of itself.
    override _.ToString() = "CreatePostgresClusterRequest([REDACTED])"

    member this.ToCommand() : CreatePostgres =
        let storage = this.Body.Storage |> box |> Option.ofObj |> Option.map unbox<CreatePostgresClusterStorage>

        { TenantId = this.TenantId
          Name = this.Body.Name
          ResourceGroup = this.Body.ResourceGroup
          Version = this.Body.Version
          Instances = this.Body.Instances
          StorageSizeGb = storage |> Option.bind _.SizeGb
          StorageProfile = storage |> Option.map _.Profile |> Option.toObj
          ReplicationMode = this.Body.ReplicationMode
          IsolationScope = this.Body.Placement |> Option.bind _.IsolationScope
          ComputeProfile = this.Body.Placement |> Option.bind _.ComputeProfile
          Password = PostgresPassword this.Body.Password }

type CreatePostgresClusterResponse =
    { Id: string
      Placement: PlacementSummaryDto }

[<AbstractClass; Sealed>]
type CreatePostgresCluster =
    [<Extension>]
    static member MapCreatePostgresClusterEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<CreatePostgresCluster>("/", nameof CreatePostgresCluster.Handle, EndpointHttpMethod.Post)
            .WithName("CreatePostgresCluster")
            .WithDescription(
                "Creates a PostgreSQL database in the resource group with the given name. Without an isolation scope it "
                + "belongs to the default scope of the group."
            )
            .Sends<CreatePostgres>()
            .WithAuditActions(PostgresAudit.Created)
            .Produces<CreatePostgresClusterResponse>(StatusCodes.Status202Accepted)
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: CreatePostgresClusterRequest,
            [<FromServices>] mediator: IMediator,
            cancellationToken: System.Threading.CancellationToken
        ) =
        PostgresRequestBody.require request.Body (fun () ->
            task {
                let! result = mediator.Send(request.ToCommand(), cancellationToken)

                return
                    result.ToHttpResult(fun outcome ->
                        match outcome with
                        | PostgresCommandSaved saved ->
                            Results.Accepted(
                                value =
                                    { CreatePostgresClusterResponse.Id = saved.ClusterId
                                      Placement = saved.Placement }
                            )
                        | PostgresCommandRefused error -> (PostgresHttpMappings.mapCommandError error).ToHttpResult())
            })
