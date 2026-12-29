// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open FluentValidation
open MongoDB.Bson
open Pole.Actors
open Pole.Features.Core.Multitenancy
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Application.Creation
open Pole.Features.Postgres.Application.Credentials
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Mediator

/// Creates a cluster that is ready to run, with the first password that a user gives. A repository never holds a
/// password, so it creates a cluster with PreparePostgres and ConfigurePostgres.
[<RequiresTenantPermission(PostgresPermissions.Write)>]
type CreatePostgres =
    { TenantId: string
      Name: string
      ResourceGroup: string
      Version: int
      Instances: int option
      StorageSizeGb: int option
      StorageProfile: string
      ReplicationMode: PostgresReplicationMode option
      IsolationScope: string option
      ComputeProfile: string option
      Password: PostgresPassword }

    member this.Capacity: PostgresDesiredCapacity =
        { Instances = defaultArg this.Instances PostgresCluster.DefaultInstances
          Storage = defaultArg this.StorageSizeGb PostgresCluster.DefaultStorage
          ReplicationMode = defaultArg this.ReplicationMode PostgresReplicationMode.Asynchronous }

    interface IMediatorRequest<PostgresCommandOutcome>

    interface ITenantOperation with
        member this.TenantId = this.TenantId

    interface ITenantResourceCommand with
        member _.ResourceKind = PostgresClusterKind.Name
        member this.ResourceName = this.Name
        member _.Effect = ResourceCommandEffect.Apply

    interface ITenantResourceGroupByNameTarget with
        member this.ResourceGroupName = this.ResourceGroup

type CreatePostgresValidator(settings: PostgresSettings) as this =
    inherit AbstractValidator<CreatePostgres>()

    do
        this
            .RuleFor(_.Name)
            .Must(fun name -> PostgresName.IsValid name)
            .WithMessage(
                "Name must start with a lowercase letter, end with a letter or digit, and contain only lowercase "
                + $"letters, digits and hyphens (maximum {PostgresName.MaximumLength} characters)."
            )
        |> ignore

        this.RuleFor(_.ResourceGroup).NotEmpty() |> ignore
        this.RuleFor(_.StorageProfile).NotEmpty() |> ignore

        this
            .RuleFor(_.Version)
            .Must(fun version -> PostgresSettings.isSupportedVersion settings version)
            .WithMessage(
                $"Supported PostgreSQL versions are from {settings.SupportedVersions.From} to {settings.SupportedVersions.``To``}."
            )
        |> ignore

        this
            .RuleFor(_.Instances)
            .Must(fun instances -> Option.forall (fun value -> value > 0) instances)
            .WithMessage("Instances must be greater than zero.")
        |> ignore

        this
            .RuleFor(_.StorageSizeGb)
            .Must(fun storage -> Option.forall (fun value -> value > 0) storage)
            .WithMessage("Storage must be greater than zero.")
        |> ignore

        this
            .RuleFor(_.ReplicationMode)
            .Must(fun mode -> Option.forall Enum.IsDefined mode)
            .WithMessage("Replication mode is not supported.")
            .Must(fun (command: CreatePostgres) (_: PostgresReplicationMode option) ->
                PostgresReplication.valid command.Capacity.Instances command.Capacity.ReplicationMode)
            .WithMessage("Synchronous HA PostgreSQL requires at least three instances.")
        |> ignore

        this
            .RuleFor(_.Password)
            .Must(fun password -> password.IsGiven)
            .WithMessage("Password is required.")
            .Must(fun password -> password.IsStorable)
            .WithMessage("The combined UTF-8 credential values must not exceed 64 KiB.")
        |> ignore

type CreatePostgresHandler
    (
        authorizedNames: AuthorizedNames,
        actors: IActorContext,
        references: PostgresReferenceResolver,
        createCredential: CreatePostgresCredential,
        provisioning: PostgresProvisioning,
        transaction: PostgresCommandTransaction
    ) =

    interface IMediatorOutcomeHandler<CreatePostgres, PostgresCommandOutcome> with
        member _.HandleAsync(command, ct) =
            task {
                let resourceGroupId =
                    match authorizedNames.IdOf(command, actors.Current) with
                    | null -> invalidOp "An automation actor never holds a password. It sends PreparePostgres."
                    | id -> id

                let capacity = command.Capacity

                let! resolved =
                    references.ResolveAsync(
                        { TenantId = command.TenantId
                          ResourceGroupId = resourceGroupId
                          IsolationScope = command.IsolationScope
                          ComputeProfile = command.ComputeProfile
                          StorageProfile = command.StorageProfile
                          StorageSizeGb = capacity.Storage },
                        ct
                    )

                match resolved with
                | Error error -> return PostgresCommandRefused error
                | Ok selected ->
                    let cluster =
                        PostgresCluster.Create(
                            command.TenantId,
                            command.Name,
                            resourceGroupId,
                            command.Version,
                            selected.Storage.ProfileId,
                            { Id = Some(ObjectId.GenerateNewId().ToString())
                              Instances = capacity.Instances
                              Storage = capacity.Storage
                              ReplicationMode = capacity.ReplicationMode }
                        )

                    let! credential =
                        createCredential.Invoke(cluster.TenantId, cluster.Id, command.Password.Reveal(), ct)

                    match credential with
                    | PostgresError error ->
                        return PostgresCommandRefused(PostgresCommandError.Creation(CreateCredential error))
                    | PostgresSuccess credential ->
                        let preparation =
                            { Cluster = cluster
                              Placement = selected.NewPlacement()
                              StorageProfileName = selected.Storage.DisplayName }

                        return!
                            transaction.RunAsync(
                                { Cluster = cluster
                                  Mutation = CreateQuotaMutation<PostgresQuotaInput>(selected.Usage cluster) },
                                (fun session token ->
                                    provisioning.CreateAsync(preparation, credential, session, token)),
                                ct
                            )
            }
