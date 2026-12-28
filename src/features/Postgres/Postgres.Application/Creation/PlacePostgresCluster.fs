// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Creation

open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts

/// The writes that every new cluster needs, however it is created: the cluster, its registration and its placement.
type PostgresClusterPlacer
    (
        persistCreatedCluster: PersistCreatedPostgresCluster,
        resourceRegistrar: IResourceRegistrar,
        createResourceDeployment: CreateResourceDeployment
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
