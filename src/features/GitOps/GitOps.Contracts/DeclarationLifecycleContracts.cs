// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Primitives;
using Pole.Workloads;

namespace Pole.Features.GitOps.Contracts;

public sealed record GitLifecycleResourceReference(
    ResourceAddress Address,
    string ResourceId
);

public sealed record ReadLifecycleResourceRequest(
    string TenantId,
    GitLifecycleResourceReference Resource
);

// ManagedConfiguration opts into an authoritative desired-state/dependency version vector;
// its provider must cover identity, managed configuration and required mutation guards without runtime progress.
// RetainedBy has the IDs of the resources that need this one to stay, such as those whose data lives in it. While it is
// not empty, removal and replacement are refused, whatever else the plan removes. The provider must also refuse in
// RemoveAsync by itself. A plan that keeps the resource is not affected.
// OwnedBy has the ID of the resource that made this one and takes it along when it goes, such as the cluster of a
// credential. A plan can refer to it, but never adopts, removes or replaces it, and cannot refer to it while the owner
// goes. The provider must also refuse in RemoveAsync by itself.
// Erasure is set by a kind whose removal waits until the kept data is erased.
public sealed record GitLifecycleResourceSnapshot(
    GitLifecycleResourceReference Resource,
    DeclarationVersionToken Version,
    GitLifecyclePresence Presence,
    GitLifecycleProtection Protection,
    GitLifecycleVersionSemantics VersionSemantics,
    IReadOnlyList<string>? RetainedBy = null,
    string? OwnedBy = null,
    GitLifecycleErasure? Erasure = null
);

public sealed record GitLifecycleResourceAbsent;

public union ReadLifecycleResourceOutcome(
    GitLifecycleResourceSnapshot,
    GitLifecycleResourceAbsent,
    DeclarationReadBlocked);

// Constructed from the stored, confirmed action and current Mongo claim, never from HTTP input.
public sealed record GitLifecycleAuthority(
    string TenantId,
    string SourceId,
    string RunId,
    long ConfigurationRevision,
    long Generation,
    long Fence,
    string WorkerId,
    long Attempt,
    string PreviewId,
    string ActionId,
    string? Commit = null
);

public sealed record RemoveLifecycleResourceRequest(
    GitLifecycleAuthority Authority,
    GitLifecycleResourceReference Resource,
    DeclarationVersionToken Expected
);

public sealed record GitLifecycleRemovalRequested;

public sealed record GitLifecycleResourceRemoved;

public union RemoveLifecycleResourceOutcome(
    GitLifecycleRemovalRequested,
    GitLifecycleResourceRemoved,
    DeclarationPreconditionsChanged,
    DeclarationReadBlocked,
    StaleGitExecution);

public interface IDeclarativeResourceLifecycleProvider
{
    string Kind { get; }

    Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);

    Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public sealed record GitLifecycleDependency(
    GitLifecycleResourceReference Dependent,
    GitLifecycleResourceReference Target,
    DeclarationVersionToken Version,
    GitLifecycleDependencyOrder Order = GitLifecycleDependencyOrder.BeforeRemoval,
    GitLifecycleManagingResource? ManagedOn = null
);

public sealed record ReadLifecycleDependenciesRequest(
    string TenantId,
    GitLifecycleResourceReference Resource
);

// Each owner reads its own references. The engine never reads a foreign feature collection.
public interface IDeclarativeLifecycleDependencyProvider
{
    string DependencyOwner { get; }

    Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);

    Task<FenceDeclarationOutcome> FenceDependenciesAsync(
        FenceLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public sealed record FenceLifecycleDependenciesRequest(
    string TenantId,
    GitLifecycleResourceReference Resource,
    IReadOnlyList<GitLifecycleDependency> Expected
);

public sealed record GitLifecycleNoChanges : IDeclarationFailure;

public sealed record GitLifecycleRetainPolicyRequired : IDeclarationFailure;

public sealed record GitLifecycleUnsupported : IDeclarationFailure;

public sealed record GitLifecycleResourceProtected : IDeclarationFailure;

/// <summary>Another resource still uses the resource. An owner that refuses a removal itself leaves Blockers empty.</summary>
public sealed record GitLifecycleDependencyRetained : IDeclarationFailure
{
    public GitLifecycleBlockers? Blockers { get; init; }
}

/// <summary>A build or a deployment of the resource is running, so it cannot be removed yet.</summary>
public sealed record GitLifecycleOperationInProgress : IDeclarationFailure;

public sealed record GitLifecycleApprovalStale : IDeclarationFailure;

/// <summary>
///     The plan would create the resource group or isolation scope that the declaration of an adopted resource names, so
///     the existing resource cannot be there.
/// </summary>
public sealed record GitLifecycleAdoptionPlacementNotCreated : IDeclarationFailure;

/// <summary>The new name of a replaced resource belongs to another resource of the same source.</summary>
public sealed record GitLifecycleReplacementNameInUse : IDeclarationFailure;

public sealed record AdoptLifecycleResourceRequest(
    GitLifecycleAuthority Authority,
    GitOperationInput Operation,
    DeclarationVersionToken Expected
);

public sealed record GitLifecycleResourceAdopted;

public union AdoptLifecycleResourceOutcome(
    GitLifecycleResourceAdopted,
    DeclarationPreconditionsChanged,
    DeclarationReadBlocked,
    StaleGitExecution);

// Only owners needing an explicit metadata transition implement this capability.
// Expected includes the full approved resource and dependency vector.
// Match required owner entries and fence dependencies in this shared session.
// Do not require equality between the full vector and tokens from only the owner.
public interface IDeclarativeResourceAdoptionProvider
{
    Task<AdoptLifecycleResourceOutcome> AdoptAsync(
        AdoptLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public sealed record GitLifecycleApprovedResource(
    GitLifecycleResourceReference Resource,
    GitLifecycleAction Action,
    DeclarationVersionToken? Expected
);

public sealed record GitLifecycleApprovedScope(
    IReadOnlyList<GitLifecycleApprovedResource> Resources
);

public union ReadLifecycleApprovedScopeOutcome(GitLifecycleApprovedScope, StaleGitExecution);

public interface IGitLifecyclePlanGuard
{
    Task<ReadLifecycleApprovedScopeOutcome> ReadScopeAsync(
        GitLifecycleAuthority authority,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public sealed record GitPreviewResolvedReference(
    ResourceAddress Address,
    string ResourceId,
    DeclarationVersionToken? Version = null,
    GitPreviewReferenceState State = GitPreviewReferenceState.Existing
);

public sealed record PreviewLifecycleAdoptionRequest(
    string TenantId,
    CompiledDeclaration Declaration,
    string ResourceId,
    IReadOnlyList<GitPreviewResolvedReference> References
);

public sealed record GitLifecycleAdoptionPreview(
    CurrentDeclaration Current,
    DeclarationProjection Desired,
    IReadOnlyList<GitPreviewResolvedReference> ResolvedReferences
);

public union PreviewLifecycleAdoptionOutcome(GitLifecycleAdoptionPreview, DeclarationReadBlocked);

// Planning is read-only and has no fabricated run, lease or mutation authority.
public interface IDeclarativeAdoptionPreviewProvider
{
    Task<PreviewLifecycleAdoptionOutcome> PreviewAdoptionAsync(
        PreviewLifecycleAdoptionRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public interface IDeclarativeResourceViewProvider
{
    ResourceTypeId ResourceType { get; }
}

public interface IDeclarativeRegisteredResourceProvider : IDeclarativeResourceViewProvider;

public sealed record ReadPreviewReferencesRequest(
    string TenantId,
    CompiledDeclaration Consumer,
    IReadOnlyList<GitPreviewResolvedReference> References
);

public sealed record GitPreviewReferencesSnapshot(
    IReadOnlyList<GitPreviewResolvedReference> References
);

public union ReadPreviewReferencesOutcome(GitPreviewReferencesSnapshot, DeclarationReadBlocked);

// Owners validate their technical catalogs by accepted IDs, without giving preview a run authority.
public interface IDeclarativePreviewReferenceProvider
{
    Task<ReadPreviewReferencesOutcome> ReadPreviewReferencesAsync(
        ReadPreviewReferencesRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public interface IDeclarativeDerivedIdentityProvider
{
    Task<IReadOnlyList<GitPreviewResolvedReference>> ReserveDerivedIdentitiesAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public sealed record GitLifecycleDependencyCycle : IDeclarationFailure;
