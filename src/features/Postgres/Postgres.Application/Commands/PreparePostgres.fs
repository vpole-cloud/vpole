// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open FluentValidation
open MongoDB.Bson
open Pole.Actors
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.Core.Multitenancy
open Pole.Features.DeploymentTargets.Contracts
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceDeployments.Contracts
open Pole.Features.Secrets.Contracts
open Pole.Features.StorageProfiles.Contracts
open Pole.Mediator

/// The Secret and its key that hold the first password. The command never carries the password.
type PostgresBootstrapReference = { Secret: string; Key: string }

/// The IDs behind the names of a declaration. Git accepted them once, so a reused name cannot replace them.
type AcceptedPostgresReferences =
    { ClusterId: string
      ResourceGroupId: string
      IsolationScopeId: string
      DeploymentTargetId: string
      ComputeProfileId: string
      StorageProfileId: string
      BootstrapSecretId: string }

/// The first phase of a declaration: the cluster and its placement exist, but nothing runs until ConfigurePostgres.
/// Other declared resources, such as the binding of the Secret with the password, may already refer to the cluster.
[<RequiresTenantPermission(PostgresPermissions.Write)>]
type PreparePostgres =
    { TenantId: string
      Name: string
      ResourceGroup: string
      Version: int
      Capacity: PostgresDesiredCapacity
      Bootstrap: PostgresBootstrapReference
      Accepted: AcceptedPostgresReferences }

    /// Reading the Secret is enough here: only its binding to the cluster, which needs more, lets the password be used.
    member this.SecretTarget =
        ResourceTarget.KnownByName(SecretResourceType.Id.Value, this.Bootstrap.Secret, ResourceAccess.Read)

    interface IMediatorRequest<PostgresCommandOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceCommand with
        member _.ResourceKind = PostgresClusterKind.Name
        member this.ResourceName = this.Name
        member _.Effect = ResourceCommandEffect.Apply

    interface ITenantResourceGroupByNameTarget with
        member this.ResourceGroupName = this.ResourceGroup

    interface ITenantMultiResourceOperation with
        member this.AdditionalTargets = [| this.SecretTarget |]

type PreparePostgresValidator(settings: PostgresSettings) as this =
    inherit AbstractValidator<PreparePostgres>()

    do
        this.RuleFor(_.Name).Must(fun name -> PostgresName.IsValid name) |> ignore

        this.RuleFor(_.Version).Must(fun version -> PostgresSettings.isSupportedVersion settings version)
        |> ignore

        this.RuleFor(_.Capacity.Instances).GreaterThan(0) |> ignore
        this.RuleFor(_.Capacity.Storage).GreaterThan(0) |> ignore

        this
            .RuleFor(_.Capacity)
            .Must(fun capacity -> PostgresReplication.valid capacity.Instances capacity.ReplicationMode)
            .WithMessage("Synchronous HA PostgreSQL requires at least three instances.")
        |> ignore

type PreparePostgresHandler
    (
        authorizedNames: AuthorizedNames,
        actors: IActorContext,
        admitTarget: AdmitDeploymentTargetForNewWorkload,
        chooseCompute: ChooseComputeProfile,
        chooseStorage: ChooseStorageProfile,
        provisioning: PostgresProvisioning,
        transaction: PostgresCommandTransaction
    ) =

    /// Finishes each reference before it looks at the next one, so that a refusal says nothing about a later one.
    let selectReferences (command: PreparePostgres) ct =
        task {
            let accepted = command.Accepted

            let! admitted =
                admitTarget.Invoke(
                    DeploymentTargetAdmissionRequest(
                        command.TenantId,
                        PostgresResourceDeployment.ResourceType,
                        accepted.IsolationScopeId,
                        accepted.DeploymentTargetId,
                        DeploymentTargetRequiredCapabilities.None
                    ),
                    ct
                )

            match TypedResultInterop.targetAdmission admitted with
            | Error error -> return Error(PostgresCommandError.Creation(CreateTarget error))
            | Ok target ->
                let! compute =
                    chooseCompute.Invoke(
                        ChooseComputeProfileRequest(
                            ComputeProfileChoice(AcceptedComputeProfile accepted.ComputeProfileId),
                            target.Id,
                            command.TenantId,
                            PostgresResourceDeployment.ResourceType
                        ),
                        ct
                    )

                match compute.Value with
                | :? ComputeProfileResolutionError as error -> return Error(PostgresCommandError.Compute error)
                | :? ResolvedComputeProfile as profile when not (String.IsNullOrWhiteSpace profile.RuntimeClassName) ->
                    return Error PostgresCommandError.ComputeRuntimeClassUnsupported
                | :? ResolvedComputeProfile as computeProfile ->
                    let! storage =
                        chooseStorage.Invoke(
                            ChooseStorageProfileRequest(
                                StorageProfileChoice(AcceptedStorageProfile accepted.StorageProfileId),
                                target.Id,
                                command.TenantId,
                                PostgresResourceDeployment.ResourceType,
                                command.Capacity.Storage
                            ),
                            ct
                        )

                    match storage.Value with
                    | :? StorageProfileResolutionError as error -> return Error(PostgresCommandError.Storage error)
                    | :? ResolvedStorageProfile as storageProfile -> return Ok(target, computeProfile, storageProfile)
                    | _ -> return invalidOp "Unsupported PostgreSQL storage profile choice."
                | _ -> return invalidOp "Unsupported PostgreSQL compute profile choice."
        }

    interface IMediatorOutcomeHandler<PreparePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) =
            task {
                // For a user, the group and the Secret are the ones that were just authorized, whatever IDs the command
                // carries. Git has no role in a group, so for it they are the ones that its plan accepted. Only Git sends
                // this command today; YAML apply (#194) will send it as a user.
                let resourceGroupId =
                    authorizedNames.IdOf(command, actors.Current)
                    |> Option.ofObj
                    |> Option.defaultValue command.Accepted.ResourceGroupId

                let secretId =
                    authorizedNames.TargetIdOf(command, command.SecretTarget, actors.Current)
                    |> Option.ofObj
                    |> Option.defaultValue command.Accepted.BootstrapSecretId

                let! selected = selectReferences command ct

                match selected with
                | Error error -> return PostgresCommandRefused error
                | Ok(target, compute, storage) ->
                    let cluster =
                        PostgresCluster.CreatePrepared(
                            command.TenantId,
                            command.Name,
                            resourceGroupId,
                            command.Version,
                            storage.ProfileId,
                            { Id = Some command.Accepted.ClusterId
                              Instances = command.Capacity.Instances
                              Storage = command.Capacity.Storage
                              ReplicationMode = command.Capacity.ReplicationMode },
                            PostgresBootstrapCredential.Create(
                                secretId,
                                command.Bootstrap.Key,
                                ObjectId.GenerateNewId().ToString()
                            )
                        )

                    let preparation =
                        { Cluster = cluster
                          Placement =
                            { DeploymentId = ObjectId.GenerateNewId().ToString()
                              IsolationScopeId = command.Accepted.IsolationScopeId
                              Target =
                                ResolvedResourceDeploymentTarget(target.Id, target.WorkloadConfiguration.Revision, null)
                              Compute = PostgresResourceDeploymentMappings.compute compute
                              Storage = PostgresResourceDeploymentMappings.storage storage }
                          StorageProfileName = storage.DisplayName }

                    let usage =
                        PostgresQuotaInput.create
                            compute.Requests.CpuMillis
                            compute.Requests.MemoryMi
                            (int64 cluster.Spec.Storage)
                            (int64 cluster.Spec.Instances)

                    return!
                        transaction.RunAsync(
                            { Cluster = cluster
                              Mutation = CreateQuotaMutation<PostgresQuotaInput>(usage) },
                            (fun session token -> provisioning.PrepareAsync(preparation, session, token)),
                            ct
                        )
            }
