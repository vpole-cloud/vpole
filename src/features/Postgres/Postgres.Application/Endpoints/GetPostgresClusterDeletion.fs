// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open System.Runtime.CompilerServices
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Pole.Actors
open Pole.ASP.Helpers
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceConnections.Contracts
open Pole.Mediator

type GetPostgresClusterDeletionOutcome =
    | PostgresClusterDeletionConnections of ResourceDeletionConnections
    | PostgresClusterDeletionNotFound of name: string

/// Only a caller who may delete the cluster learns how many connections are hidden from them.
[<RequiresTenantPermission(PostgresPermissions.Delete)>]
type GetPostgresClusterDeletionRequest =
    { [<FromRoute>]
      Name: string
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string }

    interface IMediatorRequest<GetPostgresClusterDeletionOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceByNameOperation<PostgresCluster> with
        member this.ResourceName = this.Name

type GetPostgresClusterDeletionHandler
    (authorizedNames: AuthorizedNames, actors: IActorContext, loadConnections: LoadResourceDeletionConnections) =
    interface IMediatorOutcomeHandler<GetPostgresClusterDeletionRequest, GetPostgresClusterDeletionOutcome> with
        member _.HandleAsync(request, cancellationToken) =
            task {
                match authorizedNames.IdOf(request, actors.Current) with
                | null -> return PostgresClusterDeletionNotFound request.Name
                | clusterId ->
                    let! connections =
                        loadConnections.Invoke(
                            ResourceDeletionConnectionsRequest(
                                request.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                clusterId
                            ),
                            cancellationToken
                        )

                    return PostgresClusterDeletionConnections connections
            }

[<AbstractClass; Sealed>]
type GetPostgresClusterDeletion =
    [<Extension>]
    static member MapGetPostgresClusterDeletionEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<GetPostgresClusterDeletion>(
                "/{Name}/deletion",
                nameof GetPostgresClusterDeletion.Handle,
                EndpointHttpMethod.Get
            )
            .WithName("GetPostgresClusterDeletion")
            .WithDescription(
                "The connections that deleting the PostgreSQL database removes, and the value that confirms them. "
                + "Connections of resource groups that the caller cannot read are only counted."
            )
            .Produces<ResourceDeletionConnections>()
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: GetPostgresClusterDeletionRequest,
            [<FromServices>] mediator: IMediator,
            cancellationToken: System.Threading.CancellationToken
        ) =
        task {
            let! result = mediator.Send(request, cancellationToken)

            return
                result.ToHttpResult(fun outcome ->
                    match outcome with
                    | PostgresClusterDeletionConnections connections -> Results.Ok(connections)
                    | PostgresClusterDeletionNotFound name ->
                        (PostgresHttpMappings.mapCommandError (PostgresCommandError.NameNotFound name)).ToHttpResult())
        }
