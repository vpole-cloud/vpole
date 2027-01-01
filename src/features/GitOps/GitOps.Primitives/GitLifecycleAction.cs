// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.GitOps.Primitives;

public enum GitLifecycleAction { Adopt, Remove, Replace, Detach, Apply, Retain }

public enum GitLifecycleProtection { ConfigurationOnly, ProtectedData }

public enum GitLifecyclePresence
{
    Active,
    Deleting,

    /// <summary>It exists without effect until a deleted resource that it uses is restored or erased.</summary>
    Suspended,
}

/// <summary>Who manages a resource that blocks a lifecycle plan, seen from the source of that plan.</summary>
public enum GitLifecycleBlockerManager
{
    /// <summary>No Git source declares it.</summary>
    Manual,

    AnotherSource,

    /// <summary>The same source still declares it.</summary>
    ThisSourceDeclared,

    /// <summary>The same source removes it, but it has to be gone before the plan can start.</summary>
    ThisSourceRemoved,

    /// <summary>The same source no longer declares it, and this plan leaves it as it is.</summary>
    ThisSourceKept,
}

/// <summary>
///     vPole keeps the data of a removed resource and erases it later. Its removal ends only then.
///     <paramref name="After" /> is the time from the start of the removal, and <paramref name="AtUtc" /> is the end when
///     the removal runs already.
/// </summary>
public sealed record GitLifecycleErasure(
    TimeSpan After,
    DateTime? AtUtc = null
);

public enum GitLifecycleVersionSemantics { ObservedDocuments, ManagedConfiguration }

public enum GitPreviewReferenceState { Existing, Planned }

public enum GitLifecycleMutationEffect { Adopt, Remove }

public enum GitLifecycleDependencyOrder
{
    BeforeRemoval,
    AfterRemovalRequested,
    AfterDependentRemovalRequested,
}
