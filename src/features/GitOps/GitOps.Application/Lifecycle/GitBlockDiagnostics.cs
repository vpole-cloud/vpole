// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;

namespace Pole.Features.GitOps.Application.Lifecycle;

/// <summary>Turns a typed refusal into the diagnostic that a run stores and a preview answers with.</summary>
internal static class GitBlockDiagnostics
{
    /// <summary>The code of a refusal that no provider can describe. Its content is never shown.</summary>
    private const string Undescribed = "LifecyclePreviewBlocked";

    public static GitRunDiagnostic Of(GitPreviewRejected rejected, DeclarativeProviderRegistry providers) => new(
        Code(rejected, providers),
        null,
        null,
        null,
        Block(rejected.Failure, rejected.Resource));

    public static GitRunBlock? Block(IDeclarationFailure failure, GitResourceIdentity? resource)
    {
        var blockers = (failure as GitLifecycleDependencyRetained)?.Blockers;
        var missing = (failure as DeclarationReferenceUnavailable)?.Address;
        return resource is null && blockers is null && missing is null
            ? null
            : new GitRunBlock(
                resource,
                missing is null ? null : new GitRunMissingReference(missing.Kind, missing.Name),
                blockers?.Items.Select(Blocker).ToImmutableArray() ?? [],
                blockers?.Total ?? 0);
    }

    private static string Code(GitPreviewRejected rejected, DeclarativeProviderRegistry providers)
    {
        if (DeclarationFailureDiagnostics.CommonCode(rejected.Failure) is { } common)
            return common;
        if (rejected.Resource is not { } resource || providers.Find(resource.Kind) is not { } provider)
            return Undescribed;
        try
        {
            return provider.DescribeFailure(rejected.Failure);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // A provider that forgot a failure must not turn a blocked plan into a failed one.
            return Undescribed;
        }
    }

    private static GitRunBlocker Blocker(GitLifecycleBlocker blocker) => new(
        Identity(blocker.Dependent),
        Identity(blocker.Required),
        blocker.ManagedBy,
        blocker.SourceId,
        blocker.Presence,
        blocker.ManagedOn is { } page ? new GitRunBlockerPage(page.ResourceType.Value, page.ResourceId) : null);

    private static GitResourceIdentity Identity(GitLifecycleResourceReference reference) => new(
        reference.Address.Kind,
        reference.Address.Name,
        reference.ResourceId);
}
