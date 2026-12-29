// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Lifecycle

open System
open System.Threading.Tasks
open MassTransit
open Pole.Features.Postgres.Application
open Pole.Features.Postgres.Application.Common
open Pole.Features.ResourceDeployments.Events

type FinalizePostgresClusterDeletionConsumer(finalizeDeletion: FinalizePostgresClusterDeletion) =
    interface IConsumer<ResourceDeploymentDeletedEvent> with
        member _.Consume(context) =
            let message = context.Message

            if message.ResourceType <> PostgresResourceDeployment.ResourceType.Value then
                Task.CompletedTask
            else
                task {
                    let! result =
                        finalizeDeletion.Invoke(
                            message.EventCore.TenantId,
                            message.ResourceId,
                            context.CancellationToken
                        )

                    match result with
                    | PostgresSuccess() -> ()
                    | PostgresError(PostgresClusterDeletionFinalizationConflict clusterId) ->
                        raise (
                            InvalidOperationException($"PostgreSQL deletion finalization conflicted for '{clusterId}'.")
                        )
                    | PostgresError(PostgresClusterDeletionDeploymentPurgeConflict conflict) ->
                        raise (
                            InvalidOperationException(
                                $"PostgreSQL deployment purge conflicted while finalizing '{conflict.ResourceId}'."
                            )
                        )
                    | PostgresError(PostgresClusterDeletionSecretConflict _) ->
                        raise (
                            InvalidOperationException(
                                $"PostgreSQL managed Secret release conflicted while finalizing '{message.ResourceId}'."
                            )
                        )
                    | PostgresError(PostgresClusterDeletionRegistrationConflict _) ->
                        raise (
                            InvalidOperationException(
                                $"PostgreSQL resource registration conflicted while finalizing '{message.ResourceId}'."
                            )
                        )
                }
