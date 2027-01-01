// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Declarations

open System
open System.Threading
open System.Threading.Tasks
open Pole.Database
open Pole.Features.GitOps.Contracts
open Pole.Features.GitOps.Primitives
open Pole.Features.Postgres.Application.Clusters
open Pole.Features.Postgres.Application.Commands
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Domain
open Pole.Features.ResourceDeployments.Contracts
open Pole.Mediator

/// Sends the command of a planned operation, with the IDs that Git accepted for its names, and translates the outcome.
/// The command itself decides and writes; it runs as the scope's Git actor.
type PostgresDeclarationExecution
    (
        commands: IGitOperationCommands,
        reader: PostgresPlanningReader,
        transactions: MongoRunTransaction,
        mediator: IMediator
    ) =

    let failed (operation: GitOperation) (failure: IDeclarationFailure) =
        GitOperationResult(operation.ResourceId, failure)

    let rejected operation reason =
        failed operation (PostgresDeclarations.failure reason)

    let changed operation =
        failed operation (DeclarationPreconditionsChanged())

    let toCommand (operation: GitOperation) (accepted: PostgresPlanningDependencies) =
        let tenantId = operation.Context.TenantId
        let name = operation.Declaration.Address.Name
        let spec = DeclarationJson.Read<PostgresDeclaration> operation.Declaration.Spec
        let catalog = accepted.Catalog

        if operation.Phase = DeclarationPhase.Prepare then
            { TenantId = tenantId
              Name = name
              ResourceGroup = spec.ResourceGroup
              Version = spec.Version
              Capacity =
                { Instances = PostgresDeclarations.instances spec
                  Storage = spec.Storage.SizeGb
                  ReplicationMode = PostgresDeclarations.replicationMode spec }
              Bootstrap =
                { Secret = spec.BootstrapPassword.Secret
                  Key = spec.BootstrapPassword.Key }
              Accepted =
                { ClusterId = operation.ResourceId
                  ResourceGroupId = catalog.Scope.ResourceGroupId
                  IsolationScopeId = catalog.Scope.IsolationScopeId
                  DeploymentTargetId = catalog.Target.Target.Id
                  ComputeProfileId = catalog.Compute.ComputeProfileId
                  StorageProfileId = catalog.Storage.Configuration.StorageProfileId
                  BootstrapSecretId = accepted.BootstrapSecretId } }
            :> IMediatorRequest<PostgresCommandOutcome>
        else
            { TenantId = tenantId
              Name = name
              Instances = Some(PostgresDeclarations.instances spec)
              StorageSizeGb = Some spec.Storage.SizeGb
              ReplicationMode = Some(PostgresDeclarations.replicationMode spec)
              ComputeProfile = Some spec.Placement.ComputeProfile
              ExpectedVersions = None
              Accepted =
                Some
                    { ClusterId = operation.ResourceId
                      ComputeProfileId = catalog.Compute.ComputeProfileId } }
            :> IMediatorRequest<PostgresCommandOutcome>

    let creationFailed operation error =
        match error with
        | CreateNameAlreadyExists _
        | CreateState _ -> rejected operation PostgresDeclarationError.ExplicitAdoptionRequired
        | CreateTarget _ -> rejected operation PostgresDeclarationError.DeploymentTargetUnavailable
        | CreateCompute _ -> rejected operation PostgresDeclarationError.ComputeProfileUnavailable
        | CreateStorage _ -> rejected operation PostgresDeclarationError.StorageProfileUnavailable
        | CreateRegistration _ -> rejected operation PostgresDeclarationError.ResourceRegistrationUnavailable
        | CreateDeployment _ -> rejected operation PostgresDeclarationError.PlacementUnavailable
        | CreateCredential _ -> rejected operation PostgresDeclarationError.BootstrapCredentialUnavailable
        | CreateQuota _ -> rejected operation PostgresDeclarationError.QuotaUnavailable

    let refused (operation: GitOperation) error =
        match error with
        | PostgresCommandError.Declined declined -> (declined :?> GitActorDeclined).Result
        | PostgresCommandError.NameNotFound _
        | PostgresCommandError.RevisionChanged _
        | PostgresCommandError.BootstrapSecretChanged -> changed operation
        | PostgresCommandError.Conflict(_, PostgresMutationConflictReason.GitOwnedConfiguration) ->
            failed operation (GitDeclarationOwnershipConflict())
        | PostgresCommandError.Conflict _ -> changed operation
        | PostgresCommandError.Placement error ->
            match error.Value with
            | :? ResourceDeploymentChanged
            | :? ResourceDeploymentComputeConfigurationChanged -> changed operation
            | _ -> rejected operation PostgresDeclarationError.PlacementUnavailable
        | PostgresCommandError.ClusterDeleting _ -> rejected operation PostgresDeclarationError.ResourceDeleting
        | PostgresCommandError.StorageShrinkUnsupported _ ->
            rejected operation PostgresDeclarationError.StorageShrinkUnsupported
        | PostgresCommandError.ComputeRuntimeClassUnsupported ->
            rejected operation PostgresDeclarationError.ComputeRuntimeClassUnsupported
        | PostgresCommandError.ReferenceUnavailable(reference, _) ->
            rejected operation (PostgresDeclarations.unavailable reference)
        | PostgresCommandError.Compute _ -> rejected operation PostgresDeclarationError.ComputeProfileUnavailable
        | PostgresCommandError.Storage _ -> rejected operation PostgresDeclarationError.StorageProfileUnavailable
        | PostgresCommandError.Creation error -> creationFailed operation error
        | PostgresCommandError.Quota _ -> rejected operation PostgresDeclarationError.QuotaUnavailable
        | PostgresCommandError.BootstrapSecretUnavailable reason ->
            failed operation ({ Reason = reason }: PostgresSecretDeclarationRejected)
        | PostgresCommandError.BootstrapProtectionUnavailable ->
            rejected operation PostgresDeclarationError.BootstrapProtectionUnavailable
        | PostgresCommandError.BootstrapValuesTooLarge ->
            rejected operation PostgresDeclarationError.BootstrapValuesTooLarge
        // The schema of the declaration already refuses such a replication mode, and only a removal has the others.
        | PostgresCommandError.SynchronousHaRequired _
        | PostgresCommandError.KeptByManagedDatabases _
        | PostgresCommandError.ConnectionsNotConfirmed _
        | PostgresCommandError.DeletionPlacementMissing _
        // Only a user can ask for these.
        | PostgresCommandError.RestoreUnavailable _
        | PostgresCommandError.EraseUnavailable _ ->
            rejected operation PostgresDeclarationError.UnexpectedOperation

    let send (operation: GitOperation) (ct: CancellationToken) =
        task {
            let actionable =
                operation.Plan.Decision :? CreateDeclarationPlan
                || operation.Plan.Decision :? UpdateDeclarationPlan

            if
                not actionable
                || (operation.Phase <> DeclarationPhase.Prepare
                    && operation.Phase <> DeclarationPhase.Configure)
            then
                return rejected operation PostgresDeclarationError.UnexpectedOperation
            else
                let! loaded =
                    transactions.InvokeOutcomeAsync<Result<PostgresPlanningDependencies, IDeclarationFailure>>(
                        (fun transaction token ->
                            task {
                                let! value = reader.ReadAsync(operation.Input, transaction.Session, token)
                                return transaction.Commit value
                            }),
                        ct
                    )

                match loaded with
                | Error failure -> return failed operation failure
                // The cluster appeared or disappeared after the plan was made.
                | Ok accepted when (operation.Phase = DeclarationPhase.Prepare) <> accepted.Current.IsNone ->
                    return changed operation
                | Ok accepted ->
                    let! sent = mediator.Send(toCommand operation accepted, ct)

                    return
                        match sent.Value with
                        | :? PostgresCommandOutcome as outcome ->
                            match outcome with
                            | PostgresCommandSaved _ -> GitOperationResult(operation.ResourceId, Changed = true)
                            | PostgresCommandRefused error -> refused operation error
                        // The operation's actor covers exactly this command, so the pipeline has no reason to refuse it.
                        | :? PipelineRejected -> rejected operation PostgresDeclarationError.UnexpectedOperation
                        | _ -> invalidOp "Unsupported PostgreSQL command result."
        }

    member _.ApplyAsync(operation: GitOperation, ct: CancellationToken) : Task<GitOperationResult> =
        commands.RunAsync(
            operation,
            Func<CancellationToken, Task<GitOperationResult>>(fun token -> send operation token),
            ct
        )
