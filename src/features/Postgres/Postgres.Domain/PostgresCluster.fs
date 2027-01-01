// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Domain

open System
open MongoDB.Bson
open MongoDB.Bson.Serialization.Attributes
open Pole.Multitenancy.Primitives
open Pole.Workloads

type PostgresClusterSpec =
    { Instances: int
      Storage: int
      StorageProfileId: string
      Version: int
      Bootstrap: PostgresClusterBootstrap
      [<BsonRepresentation(BsonType.String)>]
      ReplicationMode: PostgresReplicationMode }

[<AbstractClass>]
[<BsonDiscriminator(RootClass = true)>]
[<BsonKnownTypes(typeof<ActivePostgresClusterLifecycle>,
                 typeof<DeletingPostgresClusterLifecycle>,
                 typeof<PurgingPostgresClusterLifecycle>)>]
type PostgresClusterLifecycle() = class end

and [<BsonDiscriminator("active")>] ActivePostgresClusterLifecycle() =
    inherit PostgresClusterLifecycle()

/// Stopped, with its data kept until the deadline.
and [<BsonDiscriminator("deleting")>] DeletingPostgresClusterLifecycle
    (requestedAtUtc: DateTime, deletionDeadlineUtc: DateTime) =
    inherit PostgresClusterLifecycle()

    member _.RequestedAtUtc = requestedAtUtc
    member _.DeletionDeadlineUtc = deletionDeadlineUtc

/// The deadline has passed, and the data is being erased. The document goes when that is confirmed.
and [<BsonDiscriminator("purging")>] PurgingPostgresClusterLifecycle
    (requestedAtUtc: DateTime, deletionDeadlineUtc: DateTime) =
    inherit PostgresClusterLifecycle()

    member _.RequestedAtUtc = requestedAtUtc
    member _.DeletionDeadlineUtc = deletionDeadlineUtc

type PostgresCluster =
    { [<BsonId>]
      [<BsonRepresentation(BsonType.ObjectId)>]
      Id: string
      [<BsonRepresentation(BsonType.ObjectId)>]
      TenantId: string
      Name: string
      [<BsonRepresentation(BsonType.ObjectId)>]
      ResourceGroupId: string
      Spec: PostgresClusterSpec
      Revision: int64
      Lifecycle: PostgresClusterLifecycle
      Provisioning: PostgresProvisioningState
      PlanningFence: int64 }

    interface ITenantOwned with
        member this.TenantId = this.TenantId

    interface IResourceGroupOwned with
        member this.ResourceGroupId = this.ResourceGroupId

    static member Create
        (
            tenantId: string,
            name: string,
            resourceGroupId: string,
            version: int,
            storageProfileId: string,
            options: CreatePostgresClusterOptions
        ) =
        if options.Instances < 1 then
            invalidArg (nameof options) "PostgreSQL instances must be positive."

        PostgresReplication.require options.Instances options.ReplicationMode

        if options.Storage < 1 then
            invalidArg (nameof options) "PostgreSQL storage must be positive."

        { Id = defaultArg options.Id (ObjectId.GenerateNewId().ToString())
          TenantId = tenantId
          Name = name
          ResourceGroupId = resourceGroupId
          Spec =
            { Instances = options.Instances
              Storage = options.Storage
              StorageProfileId = storageProfileId
              Version = version
              Bootstrap = FreshPostgresBootstrap()
              ReplicationMode = options.ReplicationMode }
          Revision = 1L
          Lifecycle = ActivePostgresClusterLifecycle()
          Provisioning = DirectPostgresProvisioning()
          PlanningFence = 0L }

    static member CreatePrepared
        (
            tenantId: string,
            name: string,
            resourceGroupId: string,
            version: int,
            storageProfileId: string,
            options: CreatePostgresClusterOptions,
            bootstrap: PostgresBootstrapCredential
        ) =
        let validated =
            PostgresBootstrapCredential.Create(
                bootstrap.SourceSecretId,
                bootstrap.SourceKey,
                bootstrap.CredentialId
            )

        let cluster =
            PostgresCluster.Create(tenantId, name, resourceGroupId, version, storageProfileId, options)

        { cluster with
            Provisioning = PreparedPostgresProvisioning(validated) }

    [<BsonIgnore>]
    member this.IsPrepared = this.Provisioning :? PreparedPostgresProvisioning

    /// A user or Git deleted it, and its data is kept or being erased. Nobody can use or configure it.
    [<BsonIgnore>]
    member this.IsDeleted =
        match this.Lifecycle with
        | :? DeletingPostgresClusterLifecycle
        | :? PurgingPostgresClusterLifecycle -> true
        | _ -> false

    /// A restore is possible only while the stored deadline has not passed.
    member this.IsRestorable(nowUtc: DateTime) =
        match this.Lifecycle with
        | :? DeletingPostgresClusterLifecycle as deleting -> not (PostgresCluster.window(deleting).IsOver nowUtc)
        | _ -> false

    /// The data waits for its erasure or is being erased, and nothing can bring it back.
    member this.IsBeingErased(nowUtc: DateTime) =
        this.IsDeleted && not (this.IsRestorable nowUtc)

    member this.AdoptConfigured(bootstrap: PostgresBootstrapCredential) =
        if not (this.Lifecycle :? ActivePostgresClusterLifecycle) then
            invalidOp "Only an active PostgreSQL cluster can be adopted."

        let validated =
            PostgresBootstrapCredential.Create(
                bootstrap.SourceSecretId,
                bootstrap.SourceKey,
                bootstrap.CredentialId
            )

        match this.Provisioning with
        | :? DirectPostgresProvisioning ->
            { this with
                Provisioning = ConfiguredPostgresProvisioning(validated)
                Revision = PostgresCluster.incrementRevision this.Revision }
        | :? ConfiguredPostgresProvisioning as configured when configured.Bootstrap = validated -> this
        | _ -> invalidOp "Adoption cannot replace an existing PostgreSQL bootstrap identity."

    member this.EnsureConfigured() =
        if not (this.Lifecycle :? ActivePostgresClusterLifecycle) then
            invalidOp "Only an active PostgreSQL cluster can be applied."

        match this.Provisioning with
        | :? DirectPostgresProvisioning
        | :? ConfiguredPostgresProvisioning -> ()
        | :? PreparedPostgresProvisioning -> invalidOp "The PostgreSQL cluster has not completed configuration."
        | _ -> invalidOp "Unsupported PostgreSQL provisioning state."

    member this.ConfigurePrepared(capacity: PostgresDesiredCapacity) =
        if not (this.Lifecycle :? ActivePostgresClusterLifecycle) then
            invalidOp "A deleting PostgreSQL cluster cannot be configured."

        if capacity.Instances < 1 || capacity.Storage < 1 then
            invalidArg "capacity" "PostgreSQL instances and storage must be positive."

        PostgresReplication.require capacity.Instances capacity.ReplicationMode

        match this.Provisioning with
        | :? PreparedPostgresProvisioning as prepared ->
            { this with
                Spec =
                    { this.Spec with
                        Instances = capacity.Instances
                        Storage = capacity.Storage
                        ReplicationMode = capacity.ReplicationMode }
                Provisioning = ConfiguredPostgresProvisioning(prepared.Bootstrap)
                Revision = PostgresCluster.incrementRevision this.Revision }
        | :? ConfiguredPostgresProvisioning when
            this.Spec.Instances = capacity.Instances && this.Spec.Storage = capacity.Storage &&
            this.Spec.ReplicationMode = capacity.ReplicationMode
            ->
            this
        | _ -> invalidOp "Only a prepared declarative PostgreSQL cluster can complete bootstrap."

    member this.UpdateDesiredState(instances: int, storage: int, replicationMode: PostgresReplicationMode) =
        if instances < 1 then
            invalidArg (nameof instances) "PostgreSQL instances must be positive."

        if storage < 1 then
            invalidArg (nameof storage) "PostgreSQL storage must be positive."

        PostgresReplication.require instances replicationMode
        this.EnsureConfigured()

        { this with
            Spec =
                { this.Spec with
                    Instances = instances
                    Storage = storage
                    ReplicationMode = replicationMode }
            Revision = PostgresCluster.incrementRevision this.Revision }

    /// Keeps the data of an active cluster until the deadline. A prepared one is due for its erasure at once.
    member this.BeginDeletion(nowUtc: DateTime, retention: TimeSpan) =
        if this.IsDeleted then
            this
        else
            // A prepared cluster never stored data, and a restore would skip its Configure step.
            let window =
                RetentionWindow.Start(nowUtc, (if this.IsPrepared then TimeSpan.Zero else retention))

            this.NextRevision(DeletingPostgresClusterLifecycle(window.StartedAtUtc, window.EndsAtUtc))

    member this.Restore(nowUtc: DateTime) =
        if not (this.IsRestorable nowUtc) then
            invalidOp "The PostgreSQL cluster cannot be restored."

        this.NextRevision(ActivePostgresClusterLifecycle())

    /// The deadline becomes now, and the retention job erases the data as it does at every deadline. So there is one
    /// way to erase, and after this nobody can restore.
    member this.EraseNow(nowUtc: DateTime) =
        match this.Lifecycle with
        | :? DeletingPostgresClusterLifecycle as deleting when this.IsRestorable nowUtc ->
            this.NextRevision(DeletingPostgresClusterLifecycle(deleting.RequestedAtUtc, nowUtc))
        | _ -> invalidOp "Only a deleted cluster that can still be restored can be erased."

    member this.BeginPurge(nowUtc: DateTime) =
        match this.Lifecycle with
        | :? DeletingPostgresClusterLifecycle as deleting when not (this.IsRestorable nowUtc) ->
            this.NextRevision(PurgingPostgresClusterLifecycle(deleting.RequestedAtUtc, deleting.DeletionDeadlineUtc))
        | _ -> invalidOp "Only a deleted cluster whose deadline has passed can be erased."

    member private this.NextRevision(lifecycle: PostgresClusterLifecycle) =
        { this with
            Lifecycle = lifecycle
            Revision = PostgresCluster.incrementRevision this.Revision }

    static member private window(deleting: DeletingPostgresClusterLifecycle) : RetentionWindow =
        RetentionWindow(deleting.RequestedAtUtc, deleting.DeletionDeadlineUtc)

    static member private incrementRevision(revision: int64) =
        if revision = Int64.MaxValue then
            raise (OverflowException("PostgreSQL cluster revision overflowed."))

        revision + 1L

and CreatePostgresClusterOptions =
    { Id: string option
      Instances: int
      Storage: int
      ReplicationMode: PostgresReplicationMode }

[<RequireQualifiedAccess>]
module PostgresCluster =
    [<Literal>]
    let DefaultInstances = 1

    [<Literal>]
    let DefaultStorage = 1
