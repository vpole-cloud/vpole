// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Primitives;
using Pole.Workloads;

namespace Pole.Features.GitOps.Contracts;

/// <summary>
///     The resource on whose page another resource is managed, for a resource without a page of its own: a connection is
///     created and deleted on the page of its source.
/// </summary>
public sealed record GitLifecycleManagingResource(
    ResourceTypeId ResourceType,
    string ResourceId
);

/// <summary>A resource outside the plan that still uses a resource the plan removes or replaces.</summary>
/// <param name="Dependent">The resource that blocks the plan.</param>
/// <param name="Required">The resource of the plan that it uses.</param>
/// <param name="ManagedBy">Who has to remove the dependent first.</param>
/// <param name="SourceId">The other Git source, only for <see cref="GitLifecycleBlockerManager.AnotherSource" />.</param>
/// <param name="Presence">Null when the kind has no lifecycle provider or the resource could not be read.</param>
/// <param name="ManagedOn">Null when the dependent has a page of its own, or none at all.</param>
public sealed record GitLifecycleBlocker(
    GitLifecycleResourceReference Dependent,
    GitLifecycleResourceReference Required,
    GitLifecycleBlockerManager ManagedBy,
    string? SourceId,
    GitLifecyclePresence? Presence,
    GitLifecycleManagingResource? ManagedOn
);

/// <summary>The first blockers in a stable order. <paramref name="Total" /> also counts the ones left out.</summary>
public sealed record GitLifecycleBlockers(
    IReadOnlyList<GitLifecycleBlocker> Items,
    int Total
);
