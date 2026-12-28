// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Contracts;

/// <summary>
///     An action of a plan on an existing resource. <see cref="ChangedFields" /> are the paths in the owner's projection
///     that <see cref="GitLifecycleAction.Apply" /> or <see cref="GitLifecycleAction.Adopt" /> changes, such as
///     <c>configuration.destinationId</c>; they are empty for the other actions.
/// </summary>
public sealed record ReadLifecycleWarningsRequest(
    string TenantId,
    string ResourceId,
    GitLifecycleAction Action,
    ImmutableArray<string> ChangedFields
);

// Optional owner extension. Return stable policy codes only, never configuration, credential
// values or names of resources: a reader of the plan may not see everything that the resource refers to.
public interface IDeclarativeLifecycleWarningProvider
{
    Task<IReadOnlyList<string>> ReadLifecycleWarningsAsync(
        ReadLifecycleWarningsRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}
