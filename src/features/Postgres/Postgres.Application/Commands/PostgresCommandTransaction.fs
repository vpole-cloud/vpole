// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Commands

open System
open System.Threading
open System.Threading.Tasks
open MongoDB.Driver
open Pole.Actors
open Pole.Features.Audit.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain
open Pole.Features.Quotas.Contracts
open Pole.Features.ResourceConnections.Contracts
open Pole.Features.ResourceDeployments.Contracts

/// What a step wrote. Without an audit entry, Changed says whether the actor still has a change to record.
type PlacedPostgres =
    { Cluster: PostgresCluster
      Placement: PlacementSummaryDto
      AuditEntry: ActorAuditEntry option
      Changed: bool
      LostConnections: LostResourceConnections option }

type PostgresUsageChange =
    { Cluster: PostgresCluster
      Mutation: QuotaMutation<PostgresQuotaInput> }

/// Runs the writes of one command in one transaction with its quota usage and the record of its actor.
type PostgresCommandTransaction(quotas: IQuotaUsageReservation, transaction: IActorCommandTransaction) =
    let saved (placed: PlacedPostgres) mutation =
        ActorCommandStep<PostgresCommandOutcome>(
            ActorCommandWritten<PostgresCommandOutcome>(
                PostgresCommandSaved
                    { ClusterId = placed.Cluster.Id
                      Placement = placed.Placement
                      LostConnections = placed.LostConnections },
                mutation
            )
        )

    let mutation (tenantId: string) placed =
        match placed.AuditEntry with
        | Some entry -> ActorMutation(tenantId, [| entry |])
        | None -> ActorMutation(tenantId, [||], ChangedWithoutEntry = placed.Changed)

    let refused error =
        ActorCommandStep<PostgresCommandOutcome>(
            ActorCommandRefused<PostgresCommandOutcome>(PostgresCommandRefused error)
        )

    let run (write: IClientSessionHandle -> CancellationToken -> Task<ActorCommandStep<PostgresCommandOutcome>>) ct =
        transaction.RunAsync<PostgresCommandOutcome>(
            Func<IClientSessionHandle, CancellationToken, Task<ActorCommandStep<PostgresCommandOutcome>>>(write),
            Func<ActorDeclined, PostgresCommandOutcome>(fun declined ->
                PostgresCommandRefused(PostgresCommandError.Declined declined)),
            ct
        )

    /// A command that changes no usage.
    member _.RunAsync
        (
            cluster: PostgresCluster,
            write: IClientSessionHandle -> CancellationToken -> Task<Result<PlacedPostgres, PostgresCommandError>>,
            ct: CancellationToken
        ) : Task<PostgresCommandOutcome> =
        run
            (fun session token ->
                task {
                    match! write session token with
                    | Error error -> return refused error
                    | Ok placed -> return saved placed (mutation cluster.TenantId placed)
                })
            ct

    member _.RunAsync
        (
            change: PostgresUsageChange,
            write: IClientSessionHandle -> CancellationToken -> Task<Result<PlacedPostgres, PostgresCommandError>>,
            ct: CancellationToken
        ) : Task<PostgresCommandOutcome> =
        task {
            let tenantId = change.Cluster.TenantId

            let! reserved =
                quotas.ReserveAsync<PostgresQuotaInput>(
                    ReserveQuotaUsageRequest<PostgresQuotaInput>(
                        tenantId,
                        PostgresQuotaResourceKey.create change.Cluster.Id,
                        change.Mutation
                    ),
                    ct
                )

            match reserved.Value with
            | :? QuotaReservationError as denied ->
                return PostgresCommandRefused(PostgresCommandError.Quota(QuotaExecutionError denied))
            | :? ReservedQuotaUsage as reservation ->
                use usage = reservation

                return!
                    run
                        (fun session token ->
                            task {
                                let! written = write session token

                                match written with
                                | Error error -> return refused error
                                | Ok placed ->
                                    let! applied = usage.ApplyAsync(session, token)

                                    match applied.Value with
                                    | :? QuotaReservationCommitError as notApplied ->
                                        return
                                            refused (PostgresCommandError.Quota(QuotaExecutionError notApplied))
                                    | _ -> return saved placed (mutation tenantId placed)
                            })
                        ct
            | _ -> return invalidOp "Unsupported PostgreSQL quota reservation outcome."
        }

    /// Checks and records the actor of a repeated command that has nothing left to change.
    member _.RunUnchangedAsync(placed: PlacedPostgres, ct: CancellationToken) =
        run (fun _ _ -> Task.FromResult(saved placed (ActorMutation(placed.Cluster.TenantId, [||])))) ct
