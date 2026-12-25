// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open System.Data.Common
open System.Runtime.CompilerServices
open FluentValidation
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Pole.ASP.Helpers
open Pole.Database
open Pole.Features.Audit.Contracts
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Domain
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Kubernetes
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator
open Pole.Validation

type GetPostgresClusterConnectionStringResponse =
    { ConnectionString: string
      Username: string
      Password: string }

type GetPostgresClusterConnectionStringOutcome =
    | PostgresClusterConnectionString of GetPostgresClusterConnectionStringResponse
    | GetPostgresClusterConnectionStringRejected of GetPostgresClusterConnectionStringError

[<RequiresTenantPermission(PostgresPermissions.CredentialsRead)>]
type GetPostgresClusterConnectionStringRequest =
    { [<FromRoute>]
      ClusterId: string
      [<Pole.ASP.Helpers.FromTenantHeader>]
      TenantId: string
      User: CurrentUser }

    interface IMediatorRequest<GetPostgresClusterConnectionStringOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceOperation<PostgresCluster> with
        member this.ResourceId = this.ClusterId

type GetPostgresClusterConnectionStringHandler
    (
        loadCluster: LoadPostgresClusterById,
        resolveCredentials: ResolvePostgresClusterCredentials,
        loadDeployment: LoadResourceDeployment,
        appendAuditRecord: AppendTenantAuditRecord,
        transactions: MongoRunTransaction
    ) =
    interface IMediatorOutcomeHandler<
        GetPostgresClusterConnectionStringRequest,
        GetPostgresClusterConnectionStringOutcome
     > with
        member _.HandleAsync(request, cancellationToken) =
            task {
                let! cluster = loadCluster.Invoke(request.TenantId, request.ClusterId, cancellationToken)

                match cluster with
                | None ->
                    return
                        GetPostgresClusterConnectionStringRejected(
                            ConnectionStringState(PostgresClusterConnectionStringNotFound request.ClusterId)
                        )
                | Some cluster when (cluster.Lifecycle :? DeletingPostgresClusterLifecycle) ->
                    return
                        GetPostgresClusterConnectionStringRejected(
                            ConnectionStringState(PostgresClusterConnectionStringDeleting cluster.Id)
                        )
                | Some cluster ->
                    let! placement =
                        loadDeployment.Invoke(
                            LoadResourceDeploymentRequest(
                                cluster.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                cluster.Id
                            ),
                            cancellationToken
                        )

                    if
                        isNull placement
                        || placement.Status <> ResourceDeploymentStatus.Applied
                        || placement.ObservedGeneration <> placement.DesiredGeneration
                    then
                        return
                            GetPostgresClusterConnectionStringRejected(
                                ConnectionStringState(PostgresClusterDeploymentNotReady cluster.Id)
                            )
                    else
                        let endpoint =
                            placement.Endpoints |> Seq.tryFind (fun item -> item.Kind = "PostgreSql")

                        match endpoint with
                        | None ->
                            return
                                GetPostgresClusterConnectionStringRejected(
                                    ConnectionStringState(PostgresClusterConnectionEndpointUnavailable cluster.Id)
                                )
                        | Some endpoint ->
                            let! credentialResult =
                                resolveCredentials.Invoke(cluster.TenantId, cluster.Id, cancellationToken)

                            match credentialResult with
                            | PostgresError error ->
                                return GetPostgresClusterConnectionStringRejected(ConnectionStringCredentials error)
                            | PostgresSuccess credentials ->
                                let connectionString = DbConnectionStringBuilder()
                                connectionString["Host"] <- endpoint.Host
                                connectionString["Port"] <- endpoint.Port
                                connectionString["Database"] <- PostgresManagedSecret.administrator
                                connectionString["Username"] <- PostgresManagedSecret.administrator
                                connectionString["Password"] <- credentials.Password
                                connectionString["SSL Mode"] <- "Disable"

                                let disclosed =
                                    { ConnectionString = connectionString.ConnectionString
                                      Username = PostgresManagedSecret.administrator
                                      Password = credentials.Password }
                                    |> PostgresClusterConnectionString

                                // The read is recorded and committed before the credential leaves the handler; a
                                // failed write surfaces as a server error and the credential is not returned.
                                return!
                                    transactions.InvokeOutcomeAsync<GetPostgresClusterConnectionStringOutcome>(
                                        (fun transaction ct ->
                                            task {
                                                do!
                                                    appendAuditRecord.Invoke(
                                                        PostgresAudit.record
                                                            cluster
                                                            PostgresAudit.ConnectionStringRead
                                                            (PostgresAudit.user request.User)
                                                            [],
                                                        transaction.Session,
                                                        ct
                                                    )

                                                return transaction.Commit(disclosed)
                                            }),
                                        cancellationToken
                                    )
            }

type GetPostgresClusterConnectionStringRequestValidator() as this =
    inherit AbstractValidator<GetPostgresClusterConnectionStringRequest>()
    do this.RuleFor(_.ClusterId).MongoObjectId("PostgreSQL cluster ID") |> ignore

[<AbstractClass; Sealed>]
type GetPostgresClusterConnectionString =
    [<Extension>]
    static member MapGetPostgresClusterConnectionStringEndpoint(endpoints: IEndpointRouteBuilder) =
        endpoints
            .MapMethod<GetPostgresClusterConnectionString>(
                "/{ClusterId}/connection-string",
                nameof GetPostgresClusterConnectionString.Handle,
                EndpointHttpMethod.Get
            )
            .WithName("GetPostgresClusterConnectionString")
            .WithAuditActions(PostgresAudit.ConnectionStringRead)
            .Produces<GetPostgresClusterConnectionStringResponse>()
        |> ignore

        endpoints

    static member Handle
        (
            [<AsParameters>] request: GetPostgresClusterConnectionStringRequest,
            [<FromServices>] mediator: IMediator,
            httpContext: HttpContext,
            cancellationToken: System.Threading.CancellationToken
        ) =
        task {
            // The body carries the administrator password: no cache may keep it.
            httpContext.Response.Headers.CacheControl <- "no-store"
            let! result = mediator.Send(request, cancellationToken)

            return
                result.ToHttpResult(fun outcome ->
                    match outcome with
                    | PostgresClusterConnectionString value -> Results.Ok(value)
                    | GetPostgresClusterConnectionStringRejected error ->
                        (PostgresHttpMappings.mapConnectionStringError error).ToHttpResult())
        }
