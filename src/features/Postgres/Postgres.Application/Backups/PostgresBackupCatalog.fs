// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Backups

open System
open System.Net
open System.Net.Http
open Microsoft.Extensions.Logging
open Pole.Features.Backups.Contracts
open Pole.Features.DeploymentTargets.Contracts

/// Reads the copies of an archive from the server process, through the addresses that its deployment target allows.
type PostgresBackupCatalog
    (
        lookupTarget: LookupDeploymentTarget,
        resolve: ResolveBackupStorageHost,
        dial: DialBackupStorage,
        logger: ILogger<PostgresBackupCatalog>
    ) =

    member _.ReadAsync(request: ListBackupCatalogRequest, ct) =
        task {
            let! found = lookupTarget.Invoke(request.DeploymentTargetId, ct)
            let listed =
                match found.Value with
                | :? DeploymentTargetLookupDto as target ->
                    target.WorkloadConfiguration.NetworkDestinations.Get(
                        DeploymentTargetNetworkDestinationsDto.BackupStorageName
                    )
                | _ -> null
            // The tenant sees the same answer as for a storage that does not respond.
            let refused (addresses: IPAddress array) (port: int) =
                logger.LogWarning(
                    "vPole does not connect to the storage of backup archive {ArchiveId}, because the address rules do not allow port {Port} of {Addresses}. A private address needs the CIDR destination {Destination}.",
                    request.Archive.ArchiveId,
                    port,
                    String.Join(", ", addresses |> Seq.map string),
                    DeploymentTargetNetworkDestinationsDto.BackupStorageName
                )
            let connection = BackupStorageConnection.createHandler resolve dial listed refused
            let answers = new BackupStorageAnswerLimit(connection)
            use http = new HttpClient(answers)
            return! BarmanCatalog.read http answers request ct
        }
