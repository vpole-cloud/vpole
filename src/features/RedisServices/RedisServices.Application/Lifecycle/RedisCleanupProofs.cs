// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.RedisServices.Application.Declarations;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Lifecycle;

internal static class RedisCleanupProofs
{
    /// <summary>
    ///     The run that removed the service waits for its erasure and accepts only the revision that it left. A step of the
    ///     deletion raises that revision, so it says so in its own transaction; any other change still stops the run.
    ///     Without such a run nothing is recorded.
    /// </summary>
    public static Task RecordDeletionStepAsync(
        this IGitLifecycleCleanupProofRecorder proofs,
        Redis before,
        Redis after,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => proofs.RecordAsync(
        new RecordGitLifecycleCleanupRequest(
            before.TenantId,
            new GitDeclaredCleanupResource(DeclarativeRedisProvider.ResourceKind, before.Id),
            $"{DeclarativeRedisProvider.ResourceKind}/{before.Id}/revision/{after.Revision}",
            [
                new GitCleanupVersionTransition(
                    DeclarationVersionKeys.Resource(DeclarativeRedisProvider.ResourceKind, before.Id),
                    before.Revision,
                    after.Revision),
            ]),
        session,
        cancellationToken);
}
