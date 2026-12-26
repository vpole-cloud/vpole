// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;

namespace Pole.Features.GitOps.Application.Lifecycle;

/// <summary>
///     The only place that shows what blocks a plan, for a new preview and for a stored run. The names of the resources
///     are for a caller who may read every resource group, because a blocker can be in any of them. Anyone else, and a
///     read without a resolved caller, gets only the number.
/// </summary>
public sealed class GitBlockViews(
    ITenantContextAccessor caller,
    ITenantPermissionEvaluator permissions,
    DeclarativeProviderRegistry providers
)
{
    public RepositoryRunDiagnosticView View(string tenant, GitRunDiagnostic diagnostic)
    {
        if (diagnostic.Block is not { } block)
            return View(diagnostic, null, null, [], 0, 0);
        return ReadsEveryGroup(tenant)
            ? View(
                diagnostic,
                block.Resource is { } resource ? Resource(resource) : null,
                block.MissingReference is { } missing ? new BlockedReferenceView(missing.Kind, missing.Name) : null,
                block.Blockers.Select(Blocker).ToArray(),
                block.BlockerTotal - block.Blockers.Length,
                0)
            : View(diagnostic, null, null, [], 0, block.BlockerTotal);
    }

    internal RepositoryRunDiagnosticView View(string tenant, GitPreviewRejected rejected) =>
        View(tenant, GitBlockDiagnostics.Of(rejected, providers));

    private bool ReadsEveryGroup(string tenant) => caller.Current is not null &&
        permissions.ReadScope is { Groups: AllResourceGroups } scope && string.Equals(
            scope.TenantId,
            tenant,
            StringComparison.OrdinalIgnoreCase);

    private static RepositoryRunDiagnosticView View(
        GitRunDiagnostic diagnostic,
        BlockedResourceView? resource,
        BlockedReferenceView? missingReference,
        IReadOnlyList<PlanBlockerView> blockers,
        int omitted,
        int hidden) => new(
        diagnostic.Code,
        diagnostic.File,
        diagnostic.Document,
        diagnostic.Field,
        resource,
        missingReference,
        blockers,
        omitted,
        hidden);

    private PlanBlockerView Blocker(GitRunBlocker blocker) => new(
        Resource(blocker.Dependent),
        Resource(blocker.Required),
        blocker.ManagedBy,
        blocker.SourceId,
        blocker.Presence,
        blocker.ManagedOn is { } page
            ? new PlanBlockerPageView(page.ResourceTypeId, page.ResourceId)
            :
            providers.Find(blocker.Dependent.Kind) is IDeclarativeResourceViewProvider own
                ?
                new PlanBlockerPageView(own.ResourceType.Value, blocker.Dependent.ResourceId)
                : null);

    private static BlockedResourceView Resource(GitResourceIdentity resource) => new(
        resource.Kind,
        resource.Name,
        resource.ResourceId);
}
