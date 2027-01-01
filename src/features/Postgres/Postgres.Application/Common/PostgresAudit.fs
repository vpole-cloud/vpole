// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open System.Globalization
open Pole.ASP.Helpers
open Pole.Features.Audit.Contracts
open Pole.Features.Postgres.Domain

/// <summary>
///     PostgreSQL audit actions. Values are stored for instance counts, storage size and profile, compute
///     profile, version and replication mode. Passwords and connection strings are never recorded: a
///     password change and a credential read record only that they happened.
/// </summary>
[<RequireQualifiedAccess>]
module PostgresAudit =
    [<Literal>]
    let Namespace = "pole/postgresql"

    [<Literal>]
    let Created = Namespace + ".created"

    [<Literal>]
    let Updated = Namespace + ".updated"

    [<Literal>]
    let DeletionRequested = Namespace + ".deletion-requested"

    [<Literal>]
    let Restored = Namespace + ".restored"

    [<Literal>]
    let ErasureRequested = Namespace + ".erasure-requested"

    [<Literal>]
    let Purged = Namespace + ".purged"

    let private retentionComponent = "pole/postgresql-retention"

    [<Literal>]
    let PasswordChanged = Namespace + ".password-changed"

    /// The administrator connection string, including its password, was disclosed to the caller.
    [<Literal>]
    let ConnectionStringRead = Namespace + ".connection-string-read"

    [<Literal>]
    let InstancesField = "instances"

    [<Literal>]
    let StorageSizeField = "storage.sizeGb"

    [<Literal>]
    let StorageProfileField = "storage.profile"

    [<Literal>]
    let ComputeProfileField = "computeProfile"

    [<Literal>]
    let VersionField = "version"

    [<Literal>]
    let ReplicationModeField = "replicationMode"

    let private valueFields: string list =
        [ InstancesField
          StorageSizeField
          StorageProfileField
          ComputeProfileField
          VersionField
          ReplicationModeField ]

    let private action id visibility (fields: string list) =
        TenantAuditAction(id, visibility, ResizeArray fields)

    let Actions =
        TenantAuditActions(
            Namespace,
            ResizeArray
                [ action Created AuditVisibility.ResourceReaders valueFields
                  action Updated AuditVisibility.ResourceReaders valueFields
                  action DeletionRequested AuditVisibility.ResourceReaders []
                  action Restored AuditVisibility.ResourceReaders []
                  action ErasureRequested AuditVisibility.ResourceReaders []
                  action Purged AuditVisibility.ResourceReaders []
                  action PasswordChanged AuditVisibility.ResourceReaders []
                  action ConnectionStringRead AuditVisibility.Administrators [] ]
        )

    let user (user: CurrentUser) : AuditActor = AuditUserActor(user.UserId, user.Email)

    let private subject (cluster: PostgresCluster) =
        AuditSubject(PostgresResourceDeployment.ResourceType.Value, cluster.Id, cluster.Name, cluster.ResourceGroupId)

    let record (cluster: PostgresCluster) actionId (actor: AuditActor) (changes: AuditChange list) =
        AppendTenantAuditRecordRequest(
            cluster.TenantId,
            actionId,
            actor,
            ResizeArray [ subject cluster ],
            ResizeArray changes
        )

    /// The data is gone. No user is involved at that moment.
    let purgedRecord (cluster: PostgresCluster) =
        record cluster Purged (AuditSystemActor retentionComponent) []

    /// The record of a command. Its transaction adds the actor.
    let entry (cluster: PostgresCluster) actionId (changes: AuditChange list) =
        ActorAuditEntry(actionId, ResizeArray [ subject cluster ], ResizeArray changes)

    let private number (value: int) = value.ToString(CultureInfo.InvariantCulture)

    /// Initial shape of a new cluster, with profiles named by their display names.
    let creationChanges (cluster: PostgresCluster) (storageProfile: string) (computeProfile: string) =
        [ AuditChange.WithValues(InstancesField, null, number cluster.Spec.Instances)
          AuditChange.WithValues(StorageSizeField, null, number cluster.Spec.Storage)
          AuditChange.WithValues(StorageProfileField, null, storageProfile)
          AuditChange.WithValues(ComputeProfileField, null, computeProfile)
          AuditChange.WithValues(VersionField, null, number cluster.Spec.Version)
          AuditChange.WithValues(ReplicationModeField, null, string cluster.Spec.ReplicationMode) ]

    /// Changed instance count, storage size, compute profile and replication mode of an accepted update.
    /// Compute profiles are (ID, display name) pairs: compared by ID, recorded by name, so a renamed
    /// profile is not a change.
    let updateChanges
        (before: PostgresCluster)
        (after: PostgresCluster)
        ((computeBeforeId, computeBefore): string * string)
        ((computeAfterId, computeAfter): string * string)
        =
        [ if before.Spec.Instances <> after.Spec.Instances then
              AuditChange.WithValues(InstancesField, number before.Spec.Instances, number after.Spec.Instances)
          if before.Spec.Storage <> after.Spec.Storage then
              AuditChange.WithValues(StorageSizeField, number before.Spec.Storage, number after.Spec.Storage)
          if computeBeforeId <> computeAfterId then
              AuditChange.WithValues(ComputeProfileField, computeBefore, computeAfter)
          if before.Spec.ReplicationMode <> after.Spec.ReplicationMode then
              AuditChange.WithValues(
                  ReplicationModeField,
                  string before.Spec.ReplicationMode,
                  string after.Spec.ReplicationMode
              ) ]
