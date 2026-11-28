// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Domain

open System
open MongoDB.Bson
open MongoDB.Bson.Serialization.Attributes

type PostgresReplicationMode =
    | Asynchronous = 0
    | SynchronousHa = 1

[<RequireQualifiedAccess>]
module PostgresReplication =
    let valid instances mode =
        Enum.IsDefined mode && (mode <> PostgresReplicationMode.SynchronousHa || instances >= 3)

    let require instances mode =
        if not (valid instances mode) then
            invalidArg "replicationMode" "Synchronous HA PostgreSQL requires at least three instances."


type PostgresDesiredCapacity =
    { Instances: int
      Storage: int
      ReplicationMode: PostgresReplicationMode }

type PostgresBootstrapCredential =
    { [<BsonRepresentation(BsonType.ObjectId)>]
      SourceSecretId: string
      SourceKey: string
      [<BsonRepresentation(BsonType.ObjectId)>]
      CredentialId: string }

    static member Create(sourceSecretId: string, sourceKey: string, credentialId: string) =
        if not (ObjectId.TryParse sourceSecretId |> fst) then
            invalidArg (nameof sourceSecretId) "A bootstrap Secret identity is required."

        if not (ObjectId.TryParse credentialId |> fst) then
            invalidArg (nameof credentialId) "A managed credential identity is required."

        if String.IsNullOrWhiteSpace sourceKey then
            invalidArg (nameof sourceKey) "A bootstrap key is required."

        { SourceSecretId = sourceSecretId
          SourceKey = sourceKey
          CredentialId = credentialId }

[<AbstractClass>]
[<BsonDiscriminator(RootClass = true)>]
[<BsonKnownTypes(typeof<DirectPostgresProvisioning>,
                 typeof<PreparedPostgresProvisioning>,
                 typeof<ConfiguredPostgresProvisioning>)>]
type PostgresProvisioningState() = class end

and [<BsonDiscriminator("direct")>] DirectPostgresProvisioning() =
    inherit PostgresProvisioningState()

and [<BsonDiscriminator("prepared")>] PreparedPostgresProvisioning(bootstrap: PostgresBootstrapCredential) =
    inherit PostgresProvisioningState()

    member _.Bootstrap = bootstrap

and [<BsonDiscriminator("configured")>] ConfiguredPostgresProvisioning(bootstrap: PostgresBootstrapCredential) =
    inherit PostgresProvisioningState()

    member _.Bootstrap = bootstrap
