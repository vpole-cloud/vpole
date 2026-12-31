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
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Quotas.Contracts.HttpMapping
open Pole.Features.ResourceDeployments.Contracts.HttpMapping
open Pole.Features.ResourceGroups.Contracts.HttpMapping
open Pole.Features.Secrets.Contracts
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

    let private refusal (status: HttpStatusCode) code title (extensions: (string * obj) list) =
        HttpProblem(
            int status,
            PoleProblemTypeId.FromCode(code),
            title,
            code,
            extensions = Dictionary<string, obj>(dict extensions)
        )

    let private mapCommandConflict clusterId (reason: PostgresMutationConflictReason) =
        match reason with
        | PostgresMutationConflictReason.SecretBindingsRequireRemoval ->
            problem
                HttpStatusCode.Conflict
                "postgres.secret-bindings-removal-required"
                "Remove Git-owned Secret bindings before deleting the PostgreSQL cluster"
                clusterId
        | PostgresMutationConflictReason.ManagedDatabaseDependency ->
            problem
                HttpStatusCode.Conflict
                "postgres.managed-database-dependency"
                "Managed databases still depend on this synchronous HA PostgreSQL cluster"
                clusterId
        | PostgresMutationConflictReason.GitOwnedConfiguration ->
            problem
                HttpStatusCode.Conflict
                "postgres.git-owned-configuration"
                "Git owns this PostgreSQL configuration"
                clusterId
        | PostgresMutationConflictReason.ExpectedRevisionConflict ->
            problem
                HttpStatusCode.Conflict
                "postgres.concurrent-change"
                "PostgreSQL cluster changed concurrently"
                clusterId
        | _ -> invalidArg (nameof reason) "Unsupported PostgreSQL mutation conflict."

    /// Where a declaration and the body of a request name it.
    let private referenceField reference =
        match reference with
        | PostgresReference.IsolationScope -> "placement.isolationScope"
        | PostgresReference.ComputeProfile -> "placement.computeProfile"
        | PostgresReference.StorageProfile -> "storage.profile"

    let mapCommandError (error: PostgresCommandError) =
        match error with
        | PostgresCommandError.NameNotFound name ->
            let missing = PostgresClusterGroupLocator.NotFound
            refusal HttpStatusCode.NotFound missing.Code missing.Title [ "name", name ]
        | PostgresCommandError.RevisionChanged clusterId ->
            problem
                HttpStatusCode.PreconditionFailed
                "postgres.revision-changed"
                "PostgreSQL cluster changed after you read it"
                clusterId
        | PostgresCommandError.KeptByManagedDatabases(clusterId, owners) ->
            refusal
                HttpStatusCode.Conflict
                "postgres.managed-database-dependency"
                "Other resources keep their data in this PostgreSQL cluster. Delete them and choose \"Erase now\" first"
                [ "clusterId", clusterId
                  "resources", owners.Visible
                  "hiddenResourceCount", owners.HiddenCount ]
        | PostgresCommandError.Conflict(clusterId, reason) -> mapCommandConflict clusterId reason
        | PostgresCommandError.ClusterDeleting clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.update-unavailable"
                "PostgreSQL cluster cannot be updated in its current lifecycle"
                clusterId
        | PostgresCommandError.SynchronousHaRequired clusterId ->
            problem
                HttpStatusCode.BadRequest
                "postgres.synchronous-ha-required"
                "Synchronous HA PostgreSQL requires at least three instances"
                clusterId
        | PostgresCommandError.StorageShrinkUnsupported clusterId ->
            problem
                HttpStatusCode.UnprocessableEntity
                "postgres.storage-shrink-unsupported"
                "PostgreSQL storage cannot shrink"
                clusterId
        | PostgresCommandError.ComputeRuntimeClassUnsupported ->
            mapCreateState CreatePostgresClusterStateError.PostgresClusterComputeRuntimeClassUnsupported
        | PostgresCommandError.ReferenceUnavailable(reference, name) ->
            refusal
                HttpStatusCode.UnprocessableEntity
                "postgres.reference-unavailable"
                "The PostgreSQL cluster refers to something that does not exist or that it cannot use"
                [ "field", referenceField reference; "name", name ]
        | PostgresCommandError.Compute value -> ComputeProfileContractHttpMappings.MapResolutionError(value)
        | PostgresCommandError.Storage value -> StorageProfileContractHttpMappings.MapResolutionError(value)
        | PostgresCommandError.Creation value -> mapCreateError value
        | PostgresCommandError.Placement value -> ResourceDeploymentContractHttpMappings.MapMutationError(value)
        | PostgresCommandError.Quota value -> QuotaContractHttpMappings.MapExecutionError(value)
        | PostgresCommandError.BootstrapSecretUnavailable reason ->
            refusal
                HttpStatusCode.Conflict
                "postgres.bootstrap-secret-unavailable"
                "The Secret with the first password is not ready for this PostgreSQL cluster"
                [ "reason", ConsumerSecretReferenceErrorCodes.Code reason ]
        | PostgresCommandError.BootstrapSecretChanged ->
            refusal
                HttpStatusCode.Conflict
                "postgres.bootstrap-secret-changed"
                "The Secret with the first password changed meanwhile"
                []
        | PostgresCommandError.BootstrapProtectionUnavailable ->
            refusal
                HttpStatusCode.ServiceUnavailable
                "postgres.credentials.protection-unavailable"
                "PostgreSQL credential protection is unavailable"
                []
        | PostgresCommandError.BootstrapValuesTooLarge ->
            refusal
                HttpStatusCode.BadRequest
                "postgres.credentials.values-too-large"
                "The combined UTF-8 credential values must not exceed 64 KiB"
                []
        | PostgresCommandError.ConnectionsNotConfirmed clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.connections-not-confirmed"
                "Read and confirm the connections that this deletion removes"
                clusterId
        | PostgresCommandError.DeletionPlacementMissing clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.deletion-deployment-missing"
                "Deleting PostgreSQL cluster has no resource deployment"
                clusterId
        | PostgresCommandError.RestoreUnavailable clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.restore-unavailable"
                "Only a deleted PostgreSQL cluster can be restored, and only until its deletion deadline"
                clusterId
        | PostgresCommandError.EraseUnavailable clusterId ->
            problem
                HttpStatusCode.Conflict
                "postgres.erase-unavailable"
                "Only a deleted PostgreSQL cluster can be erased"
                clusterId
        | PostgresCommandError.Declined declined -> ActorHttpProblemMappings.MapActorDeclined(declined)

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
