// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;

namespace Pole.Features.GitOps.Contracts;

/// <summary>One accepted operation of a GitOps run. It covers only an apply of the declaration it holds.</summary>
public sealed record GitOperationActor(
    GitOperation Operation
) : AutomationActor
{
    public override bool Covers(ResourceCommandTarget target) => target.Effect == ResourceCommandEffect.Apply &&
        target.TenantId == Operation.Context.TenantId && target.Kind == Operation.Declaration.Address.Kind &&
        target.Name == Operation.Declaration.Address.Name;
}

/// <summary>One approved removal of a GitOps run. It covers only the removal of the resource it holds.</summary>
public sealed record GitRemovalActor(
    GitLifecycleAuthority Authority,
    GitLifecycleResourceReference Resource
) : AutomationActor
{
    public override bool Covers(ResourceCommandTarget target) => target.Effect == ResourceCommandEffect.Remove &&
        target.TenantId == Authority.TenantId && target.Kind == Resource.Address.Kind &&
        target.Name == Resource.Address.Name;
}

/// <summary>
///     The Git actor stopped the command. A provider returns <see cref="Result" /> as its own result. An applied result
///     means that an earlier attempt already committed this operation, so the command had nothing left to do.
/// </summary>
public sealed record GitActorDeclined(
    GitOperationResult Result
) : ActorDeclined;

/// <summary>Runs a provider's command for an operation. The command writes through the scope's Git actor.</summary>
public interface IGitOperationCommands
{
    /// <summary>
    ///     Sends the command and returns its result. A failure is also stored as the operation's diagnostic, in a new
    ///     transaction, because the command aborted its own. That transaction repeats the checks of Git, and their
    ///     answer replaces the failure: a stale run, changed preconditions, another owner, or an earlier commit of the
    ///     same operation, which counts as applied.
    /// </summary>
    Task<GitOperationResult> RunAsync(
        GitOperation operation,
        Func<CancellationToken, Task<GitOperationResult>> command,
        CancellationToken cancellationToken);
}
