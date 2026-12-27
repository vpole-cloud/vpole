// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open System.Collections.Generic
open System.Net
open Pole.ASP.Helpers
open Pole.Features.ComputeProfiles.Contracts.HttpMapping
open Pole.Features.DeploymentTargets.Contracts.HttpMapping
open Pole.Features.Postgres.Application.Endpoints
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Application.Lifecycle
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Quotas.Contracts.HttpMapping
open Pole.Features.ResourceDeployments.Contracts.HttpMapping
open Pole.Features.ResourceGroups.Contracts.HttpMapping
open Pole.Features.StorageProfiles.Contracts.HttpMapping

[<RequireQualifiedAccess>]
module PostgresHttpMappings =
    let private problem status code title clusterId =
        let extensions = Dictionary<string, obj>()
        extensions.Add("clusterId", clusterId)
        HttpProblem(int status, PoleProblemTypeId.FromCode(code), title, code, extensions = extensions)

    /// The same 404 the Mediator returns for a cluster outside the caller's read scope.
    let private notFound clusterId =
        let problem = PostgresClusterGroupLocator.NotFound
        let extensions = Dictionary<string, obj>()
        extensions.Add(problem.ResourceIdName, clusterId)
        HttpProblem(
            int HttpStatusCode.NotFound,
            PoleProblemTypeId.FromCode(problem.Code),
            problem.Title,
            problem.Code,
            extensions = extensions
        )

    let private mapCreateState (error: CreatePostgresClusterStateError) =
        let status, code, title =
            match error with
            | PostgresClusterRestoreTargetAlreadyCreated ->
                HttpStatusCode.Conflict, "postgres.restore-target-already-created", "The restore target was already created"
            | PostgresClusterRestoreOperationUnavailable ->
                HttpStatusCode.Conflict, "postgres.restore-operation-unavailable", "The restore operation is unavailable"
            | PostgresClusterRestorePlacementChanged ->
                HttpStatusCode.Conflict, "postgres.restore-placement-changed", "Restore placement revision changed"
            | CreatePostgresClusterStateError.PostgresClusterComputeRuntimeClassUnsupported ->
                HttpStatusCode.UnprocessableEntity,
                "postgres.compute.runtime-class-unsupported",
                "CloudNativePG compute profiles cannot specify a runtime class"

        HttpProblem(int status, PoleProblemTypeId.FromCode(code), title, code)

    let private mapUpdateState (error: UpdatePostgresClusterStateError) =
        match error with
        | PostgresClusterSynchronousHaRequired clusterId ->
            problem
                HttpStatusCode.BadRequest
                "postgres.synchronous-ha-required"
                "Synchronous HA PostgreSQL requires at least three instances"
                clusterId
        | PostgresClusterStorageShrinkUnsupported clusterId ->
            problem
                HttpStatusCode.UnprocessableEntity
                "postgres.storage-shrink-unsupported"
                "PostgreSQL storage cannot shrink"
                clusterId
        | PostgresClusterUpdateNotFound clusterId ->
            notFound clusterId
        | PostgresClusterUpdateUnavailable clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.update-unavailable"
                "PostgreSQL cluster cannot be updated in its current lifecycle"
                clusterId
        | UpdatePostgresClusterStateError.PostgresClusterComputeRuntimeClassUnsupported clusterId ->
            problem
                HttpStatusCode.UnprocessableEntity
                "postgres.compute.runtime-class-unsupported"
                "CloudNativePG compute profiles cannot specify a runtime class"
                clusterId

    let private mapPasswordState (error: UpdatePostgresClusterPasswordStateError) =
        match error with
        | PostgresClusterPasswordNotFound clusterId ->
            notFound clusterId
        | PostgresClusterPasswordRotationUnavailable clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.password.rotation-unavailable"
                "Credentials cannot be rotated while the PostgreSQL cluster is being deleted"
                clusterId

    let private mapDeleteState (error: DeletePostgresClusterStateError) =
        match error with
        | PostgresClusterDeletionNotFound clusterId ->
            notFound clusterId
        | PostgresClusterDeletionResourceDeploymentMissing clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.deletion-deployment-missing"
                "Deleting PostgreSQL cluster has no resource deployment"
                clusterId

    let private mapGetById (error: GetPostgresClusterByIdError) =
        match error with
        | PostgresClusterNotFound clusterId ->
            notFound clusterId
        | PostgresClusterDeploymentUnavailable clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.deployment-unavailable"
                "The PostgreSQL resource deployment is unavailable"
                clusterId

    let private mapConnectionStringState (error: GetPostgresClusterConnectionStringStateError) =
        match error with
        | PostgresClusterConnectionStringNotFound clusterId ->
            notFound clusterId
        | PostgresClusterConnectionStringDeleting clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.connection-string.deleting"
                "A connection string is unavailable while the PostgreSQL cluster is being deleted"
                clusterId
        | PostgresClusterDeploymentNotReady clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.connection-string.deployment-not-ready"
                "The PostgreSQL deployment has not applied its current desired generation"
                clusterId
        | PostgresClusterConnectionEndpointUnavailable clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.connection-string.endpoint-unavailable"
                "The applied PostgreSQL deployment has no connection endpoint"
                clusterId

    let private mapCredential (error: PostgresCredentialError) =
        match error with
        | PostgresCredentialNotFound clusterId ->
            problem
                HttpStatusCode.NotFound
                "postgres.credentials.not-found"
                "PostgreSQL credentials were not found"
                clusterId
        | PostgresCredentialProtectionUnavailable clusterId ->
            problem
                HttpStatusCode.ServiceUnavailable
                "postgres.credentials.protection-unavailable"
                "PostgreSQL credential protection is unavailable"
                clusterId
        | PostgresCredentialRotationConflict clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.credentials.concurrent-change"
                "PostgreSQL credentials changed concurrently"
                clusterId
        | PostgresCredentialReferenceRejected clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.credentials.reference-rejected"
                "PostgreSQL managed credential ownership or placement changed"
                clusterId
        | PostgresCredentialValuesTooLarge clusterId ->
            problem
                HttpStatusCode.BadRequest
                "postgres.credentials.values-too-large"
                "The combined UTF-8 credential values must not exceed 64 KiB"
                clusterId

    let private mapUpdateConflict (error: PostgresClusterUpdateConflict) =
        match error.Reason with
        | PostgresMutationConflictReason.ManagedDatabaseDependency ->
            problem HttpStatusCode.Conflict "postgres.managed-database-dependency"
                "Managed databases still depend on this synchronous HA PostgreSQL cluster" error.ClusterId
        | PostgresMutationConflictReason.GitOwnedConfiguration ->
            problem
                HttpStatusCode.Conflict
                "postgres.git-owned-configuration"
                "Git owns this PostgreSQL configuration"
                error.ClusterId
        | PostgresMutationConflictReason.ExpectedRevisionConflict ->
            problem
                HttpStatusCode.Conflict
                "postgres.update.concurrent-change"
                "PostgreSQL cluster changed concurrently"
                error.ClusterId
        | _ -> invalidArg "error" "Unsupported PostgreSQL mutation conflict."

    let private mapDeletionConflict (error: PostgresClusterDeletionConflict) =
        match error.Reason with
        | PostgresMutationConflictReason.SecretBindingsRequireRemoval ->
            problem
                HttpStatusCode.Conflict
                "postgres.secret-bindings-removal-required"
                "Remove Git-owned Secret bindings before deleting the PostgreSQL cluster"
                error.ClusterId
        | PostgresMutationConflictReason.ManagedDatabaseDependency ->
            problem HttpStatusCode.Conflict "postgres.managed-database-dependency"
                "Managed databases still depend on this synchronous HA PostgreSQL cluster" error.ClusterId
        | PostgresMutationConflictReason.GitOwnedConfiguration ->
            problem
                HttpStatusCode.Conflict
                "postgres.git-owned-configuration"
                "Git owns this PostgreSQL configuration"
                error.ClusterId
        | PostgresMutationConflictReason.ExpectedRevisionConflict ->
            problem
                HttpStatusCode.Conflict
                "postgres.deletion.concurrent-change"
                "PostgreSQL cluster changed concurrently while deletion was being accepted"
                error.ClusterId
        | _ -> invalidArg "error" "Unsupported PostgreSQL mutation conflict."

    let private mapNameAlreadyExists (error: PostgresClusterNameAlreadyExists) =
        let extensions = Dictionary<string, obj>()
        extensions.Add("name", error.Name)

        HttpProblem(
            int HttpStatusCode.Conflict,
            PoleProblemTypeId.FromCode("postgres.name-already-exists"),
            "PostgreSQL cluster name already exists in this tenant",
            "postgres.name-already-exists",
            extensions = extensions
        )

    let mapCreateError (error: CreatePostgresClusterError) =
        match error with
        | CreateState value -> mapCreateState value
        | CreateTarget value -> DeploymentTargetContractHttpMappings.MapNewWorkloadAdmissionError(value)
        | CreateCompute value -> ComputeProfileContractHttpMappings.MapResolutionError(value)
        | CreateStorage value -> StorageProfileContractHttpMappings.MapResolutionError(value)
        | CreateCredential value -> mapCredential value
        | CreateDeployment value -> ResourceDeploymentContractHttpMappings.MapDeploymentError(value)
        | CreateRegistration value -> ResourceGroupContractHttpMappings.MapRegistrationMutationError(value)
        | CreateNameAlreadyExists value -> mapNameAlreadyExists value
        | CreateQuota value -> QuotaContractHttpMappings.MapExecutionError(value)

    let mapDeleteError (error: DeletePostgresClusterError) =
        match error with
        | DeletePostgresClusterState value -> mapDeleteState value
        | DeletePostgresClusterCompute value -> ResourceDeploymentContractHttpMappings.MapComputeError(value)
        | DeletePostgresClusterPersistence value -> mapDeletionConflict value
        | DeletePostgresClusterDeployment value -> ResourceDeploymentContractHttpMappings.MapMutationError(value)
        | DeletePostgresClusterQuota value -> QuotaContractHttpMappings.MapExecutionError(value)

    let mapUpdateError (error: UpdatePostgresClusterError) =
        match error with
        | UpdateState value -> mapUpdateState value
        | UpdateCompute value -> ComputeProfileContractHttpMappings.MapResolutionError(value)
        | UpdateCurrentCompute value -> ResourceDeploymentContractHttpMappings.MapComputeError(value)
        | UpdateStorage value -> StorageProfileContractHttpMappings.MapResolutionError(value)
        | UpdateDeployment value -> ResourceDeploymentContractHttpMappings.MapMutationError(value)
        | UpdateQuota value -> QuotaContractHttpMappings.MapExecutionError(value)
        | UpdateConflict value -> mapUpdateConflict value

    let mapPasswordError (error: UpdatePostgresClusterPasswordError) =
        match error with
        | PasswordState value -> mapPasswordState value
        | PasswordCompute value -> ResourceDeploymentContractHttpMappings.MapComputeError(value)
        | PasswordCredential value -> mapCredential value
        | PasswordDeployment value -> ResourceDeploymentContractHttpMappings.MapMutationError(value)

    let mapConnectionStringError (error: GetPostgresClusterConnectionStringError) =
        match error with
        | ConnectionStringState value -> mapConnectionStringState value
        | ConnectionStringCredentials value -> mapCredential value

    let mapGetByIdError (error: GetPostgresClusterByIdError) = mapGetById error
