// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Endpoints

open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Application.Lifecycle
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.ResourceGroups.Contracts
open Pole.Features.StorageProfiles.Contracts

type UpdatePostgresClusterPasswordStateError =
    | PostgresClusterPasswordNotFound of clusterId: string
    | PostgresClusterPasswordRotationUnavailable of clusterId: string

type UpdatePostgresClusterPasswordError =
    | PasswordState of UpdatePostgresClusterPasswordStateError
    | PasswordCompute of LoadCurrentResourceDeploymentComputeError
    | PasswordCredential of PostgresCredentialError
    | PasswordDeployment of ResourceDeploymentMutationError

type GetPostgresClusterConnectionStringStateError =
    | PostgresClusterConnectionStringNotFound of clusterId: string
    | PostgresClusterConnectionStringDeleting of clusterId: string
    | PostgresClusterDeploymentNotReady of clusterId: string
    | PostgresClusterConnectionEndpointUnavailable of clusterId: string

type GetPostgresClusterConnectionStringError =
    | ConnectionStringState of GetPostgresClusterConnectionStringStateError
    | ConnectionStringCredentials of PostgresCredentialError

type GetPostgresClusterByIdError =
    | PostgresClusterNotFound of clusterId: string
    | PostgresClusterDeploymentUnavailable of clusterId: string
