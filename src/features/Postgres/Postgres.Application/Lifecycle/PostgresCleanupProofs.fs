// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Lifecycle

open System.Threading
open MongoDB.Driver
open Pole.Features.GitOps.Contracts
open Pole.Features.Postgres.Application.Common
open Pole.Features.Postgres.Domain

[<RequireQualifiedAccess>]
module internal PostgresCleanupProofs =
    /// The run that removed the cluster waits for its erasure and accepts only the revision that it left. A step of the
    /// deletion raises that revision, so it says so in its own transaction; any other change still stops the run.
    /// Without such a run nothing is recorded.
    let recordDeletionStep
        (proofs: IGitLifecycleCleanupProofRecorder)
        (before: PostgresCluster)
        (after: PostgresCluster)
        (session: IClientSessionHandle)
        (ct: CancellationToken)
        =
        proofs.RecordAsync(
            RecordGitLifecycleCleanupRequest(
                before.TenantId,
                GitDeclaredCleanupResource(PostgresClusterKind.Name, before.Id),
                $"{PostgresClusterKind.Name}/{before.Id}/revision/{after.Revision}",
                [| GitCleanupVersionTransition(
                       DeclarationVersionKeys.Resource(PostgresClusterKind.Name, before.Id),
                       before.Revision,
                       after.Revision
                   ) |]
            ),
            session,
            ct
        )
