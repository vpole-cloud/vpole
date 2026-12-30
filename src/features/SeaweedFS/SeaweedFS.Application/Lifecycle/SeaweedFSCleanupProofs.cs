// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Lifecycle;

internal static class SeaweedFSCleanupProofs
{
    /// <summary>
    ///     The run that removed the instance waits for its purge and accepts only the revision that it left. A step of the
    ///     deletion raises that revision, so it says so in its own transaction; any other change still stops the run.
    ///     Without such a run nothing is recorded.
    /// </summary>
    public static Task RecordDeletionStepAsync(
        this IGitLifecycleCleanupProofRecorder proofs,
        SeaweedFSService before,
        SeaweedFSService after,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => proofs.RecordAsync(
        new RecordGitLifecycleCleanupRequest(
            before.TenantId,
            new GitDeclaredCleanupResource(SeaweedFSResourceDeployment.GitOpsKind, before.Id),
            $"{SeaweedFSResourceDeployment.GitOpsKind}/{before.Id}/revision/{after.Revision}",
            [
                new GitCleanupVersionTransition(
                    DeclarationVersionKeys.Resource(SeaweedFSResourceDeployment.GitOpsKind, before.Id),
                    before.Revision,
                    after.Revision),
            ]),
        session,
        cancellationToken);
}
