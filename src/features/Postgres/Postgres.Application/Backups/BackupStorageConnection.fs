// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Backups

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open Pole.Features.DeploymentTargets.Contracts

/// The addresses of a host, or an exception of the resolver.
type ResolveBackupStorageHost = delegate of host: string * cancellationToken: CancellationToken -> Task<IPAddress array>

/// Connects to the first of the addresses that answers. It gets no name, so nothing is looked up again.
type DialBackupStorage =
    delegate of addresses: IPAddress array * port: int * cancellationToken: CancellationToken -> Task<Stream>

[<RequireQualifiedAccess>]
module BackupStorageConnection =
    let dial (addresses: IPAddress array) (port: int) (ct: CancellationToken) =
        task {
            let socket = new Socket(SocketType.Stream, ProtocolType.Tcp, NoDelay = true)
            let mutable connected = false
            try
                do! socket.ConnectAsync(addresses, port, ct)
                connected <- true
                return new NetworkStream(socket, true) :> Stream
            finally
                if not connected then socket.Dispose()
        }

    /// Every connection of the handler, also one after a redirect, goes to an address that the rules allow.
    let createHandler
        (resolve: ResolveBackupStorageHost)
        (dial: DialBackupStorage)
        (listed: DeploymentTargetNetworkDestinationDto)
        (refused: IPAddress array -> int -> unit)
        =
        let connect (endpoint: DnsEndPoint) ct =
            task {
                let! addresses = resolve.Invoke(endpoint.Host, ct)
                let allowed =
                    addresses
                    |> Array.filter (fun address ->
                        DeploymentTargetConnectionRules.Allows(address, endpoint.Port, listed))
                if Array.isEmpty allowed then
                    refused addresses endpoint.Port
                    raise (HttpRequestException("BackupStorageAddressRefused"))
                return! dial.Invoke(allowed, endpoint.Port, ct)
            }
        // A proxy would look the name up itself.
        new SocketsHttpHandler(
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = Func<_, _, _>(fun context ct -> ValueTask<Stream>(connect context.DnsEndPoint ct))
        )
