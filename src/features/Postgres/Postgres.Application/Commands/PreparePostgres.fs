// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open FluentValidation
open MongoDB.Bson
open Pole.Actors
open Pole.Features.ComputeProfiles.Contracts
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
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
        references: PostgresReferenceResolver,
        provisioning: PostgresProvisioning,
        transaction: PostgresCommandTransaction
    ) =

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

                let accepted = command.Accepted

                let! selected =
                    references.SelectAsync(
                        { TenantId = command.TenantId
                          IsolationScopeId = accepted.IsolationScopeId
                          DeploymentTargetId = accepted.DeploymentTargetId
                          Compute = ComputeProfileChoice(AcceptedComputeProfile accepted.ComputeProfileId)
                          Storage = StorageProfileChoice(AcceptedStorageProfile accepted.StorageProfileId)
                          StorageSizeGb = command.Capacity.Storage },
                        ct
                    )

                match selected with
                | Error error -> return PostgresCommandRefused error
                | Ok selected ->
                    let cluster =
                        PostgresCluster.CreatePrepared(
                            command.TenantId,
                            command.Name,
                            resourceGroupId,
                            command.Version,
                            selected.Storage.ProfileId,
                            { Id = Some accepted.ClusterId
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
                          Placement = selected.NewPlacement()
                          StorageProfileName = selected.Storage.DisplayName }

                    return!
                        transaction.RunAsync(
                            { Cluster = cluster
                              Mutation = CreateQuotaMutation<PostgresQuotaInput>(selected.Usage cluster) },
                            (fun session token -> provisioning.PrepareAsync(preparation, session, token)),
                            ct
                        )
            }
