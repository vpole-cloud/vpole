// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Creation

open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.Secrets.Contracts

/// The writes of a new cluster, however it is created: the cluster, its registration and its placement, then the
/// credential of one that runs at once.
type PostgresClusterPlacer
    (
        persistCreatedCluster: PersistCreatedPostgresCluster,
        resourceRegistrar: IResourceRegistrar,
        createResourceDeployment: CreateResourceDeployment,
        createBoundSecret: CreateBoundManagedSecret
    ) =

    member _.PlaceAsync
        (
            cluster: PostgresCluster,
            placement: CreateResourceDeploymentRequest,
            session: IClientSessionHandle,
            cancellationToken: CancellationToken
        ) : Task<Result<PlacementSummaryDto, CreatePostgresClusterError>> =
        task {
            let! persisted = persistCreatedCluster.Invoke(session, cluster, cancellationToken)

            match persisted with
            | PostgresError error -> return Error(CreateNameAlreadyExists error)
            | PostgresSuccess() ->
                let! registration =
                    resourceRegistrar.RegisterAsync(
                        RegisterResourceRequest(
                            cluster.TenantId,
                            cluster.ResourceGroupId,
                            ResourceRegistrationDescriptor(
                                PostgresResourceDeployment.ResourceType,
                                cluster.Id,
                                cluster.Name
                            )
                        ),
                        session,
                        cancellationToken
                    )

                match TypedResultInterop.resourceRegistration registration with
                | Error error -> return Error(CreateRegistration error)
                | Ok _ ->
                    let! deployment = createResourceDeployment.Invoke(placement, session, cancellationToken)

                    return
                        TypedResultInterop.createResourceDeployment deployment
                        |> Result.mapError CreateDeployment
        }

    member _.BindCredentialAsync
        (
            cluster: PostgresCluster,
            credential: PreparedManagedSecret,
            placement: PlacementSummaryDto,
            session: IClientSessionHandle,
            cancellationToken: CancellationToken
        ) : Task<Result<unit, CreatePostgresClusterError>> =
        task {
            let! bound =
                createBoundSecret.Invoke(
                    CreateBoundManagedSecretRequest(
                        credential,
                        cluster.ResourceGroupId,
                        placement.IsolationScopeId,
                        placement.DeploymentId
                    ),
                    session,
                    cancellationToken
                )

            return
                match bound.Value with
                | :? ManagedSecretFailure as error ->
                    Error(CreateCredential(PostgresCredentialErrors.fromManaged cluster.Id error))
                | :? ManagedSecretMutationSucceeded -> Ok()
                | _ -> invalidOp "Unexpected managed Secret creation outcome."
        }
