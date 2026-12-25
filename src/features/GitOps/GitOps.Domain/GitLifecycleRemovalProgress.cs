// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Domain;

public static class GitLifecycleRemovalProgress
{
    public static bool HasStarted(GitResourceIdentity resource, IEnumerable<GitOperationReceipt> receipts) =>
        receipts.Any(item => item.Blocker is null && item.Lifecycle is { } effect && effect.Subject == resource &&
            effect.Step is GitLifecycleStep.BeginRemoval or GitLifecycleStep.RemovalCompleted);

    /// <summary>
    ///     An approved plan of removals only, in which each one has started, has nothing left that needs its approval.
    /// </summary>
    public static bool HasStartedEveryRemoval(
        IEnumerable<GitPreviewOperation> operations,
        IReadOnlyCollection<GitOperationReceipt> receipts)
    {
        var actions = operations.Where(item => item.Action != GitLifecycleAction.Apply).ToArray();
        return actions.Length > 0 && actions.All(item =>
            item.Action == GitLifecycleAction.Remove && HasStarted(item.Resource, receipts));
    }

    public static bool CanBegin(
        GitResourceIdentity resource,
        IEnumerable<GitPreviewDependencySet> dependencies,
        IReadOnlyCollection<GitOperationReceipt> receipts) => dependencies.All(set => set.Dependencies.All(dependency =>
        dependency.Order switch
        {
            GitLifecycleDependencyOrder.BeforeRemoval => true,
            GitLifecycleDependencyOrder.AfterRemovalRequested => dependency.Dependent != resource ||
                HasStarted(set.Target, receipts),
            GitLifecycleDependencyOrder.AfterDependentRemovalRequested => set.Target != resource ||
                HasStarted(dependency.Dependent, receipts),
            _ => throw new ArgumentOutOfRangeException(nameof(dependencies)),
        }));
}
