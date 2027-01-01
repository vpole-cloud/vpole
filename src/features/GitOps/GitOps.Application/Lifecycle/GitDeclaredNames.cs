// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Application.Lifecycle;

/// <param name="Resource">What has the name. For a name that is only reserved, this resource does not exist.</param>
/// <param name="Failure">Why the source cannot create a resource with the name.</param>
public sealed record GitTakenName(
    GitResourceIdentity Resource,
    IDeclarationFailure Failure
);

/// <summary>
///     Finds what already has a declared name. A plan gives a new ID to everything that it creates, so a check by ID never
///     finds a resource or a reservation of somebody else with the same name.
/// </summary>
public sealed class GitDeclaredNames(
    DeclarativeProviderRegistry providers,
    IMongoCollection<ManagedDeclaration> inventory
)
{
    /// <summary>
    ///     Null when the source created the resource with this name, or when it can create one. A refused creation leaves an
    ///     entry with an ID that never existed. The entry of another source reserves the name; an entry of this source does
    ///     not make a resource that exists its own.
    /// </summary>
    public async Task<GitTakenName?> FindTakenAsync(
        GitSourceIdentity source,
        AcceptedDeclaration item,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var entry = await inventory.Find(
                session,
                ManagedDeclarationFilters.Address(source.TenantId, new ResourceAddress(item.Kind, item.Name)))
            .FirstOrDefaultAsync(ct);
        if (entry is not null && entry.SourceId != source.SourceId)
            return new GitTakenName(
                new GitResourceIdentity(entry.Kind, entry.Name, entry.ResourceId),
                new GitDeclarationOwnershipConflict());
        if (entry?.Materialization == GitResourceMaterialization.Created)
            return null;

        var id = await providers.Find(item.Kind)!.ResolveAsync(
            new ResolveDeclaredResourceRequest(source.TenantId, item.Name),
            session,
            ct);
        return id is null
            ? null
            : new GitTakenName(new GitResourceIdentity(item.Kind, item.Name, id), new DeclarationAdoptionRequired());
    }

    /// <summary>
    ///     False when a name of the plan was taken after the plan was made. The entry of a resource that the plan replaces
    ///     still belongs to the source, so such a name stays free for it.
    /// </summary>
    public async Task<bool> AreFreeAsync(
        GitPreviewSourceStamp source,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (source.Input is GitPreviewRepositoryInput { Snapshot: var snapshot })
            foreach (var item in snapshot.Resources)
                // The plan adopts a resource by its ID.
                if (await FindTakenAsync(source.Source, item, session, ct) is { } taken &&
                    (taken.Failure is not DeclarationAdoptionRequired || taken.Resource.ResourceId != item.ResourceId))
                    return false;
        return true;
    }
}
