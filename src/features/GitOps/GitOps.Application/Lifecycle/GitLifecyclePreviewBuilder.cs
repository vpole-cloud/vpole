// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Application.Lifecycle;

public enum GitLifecyclePreviewMode { ExplicitSelection, ReconciliationDiscovery }

public sealed record GitReconciliationPreviewRequest(
    RepositorySource Source,
    GitSynchronizationState Synchronization,
    GitAcceptedSnapshot Snapshot
);

/// <param name="Resource">The resource of the source that the reason is about, when it is a single one.</param>
public sealed record GitPreviewRejected(
    IDeclarationFailure Failure,
    GitResourceIdentity? Resource = null
);

public sealed record GitPreviewBuilt(
    GitOperationPreview Preview
);

public union BuildLifecyclePreviewOutcome(GitPreviewBuilt, GitPreviewRejected);

public sealed class GitLifecyclePreviewBuilder(
    IMongoCollection<ManagedDeclaration> inventory,
    IMongoCollection<GitAcceptedReference> references,
    GitLifecycleResources resources,
    GitStartedRemovals startedRemovals,
    GitLifecyclePreviewReferences previewReferences,
    GitDeclaredNames names,
    DeclarativeProviderRegistry providers,
    TimeProvider clock
)
{
    public async Task<BuildLifecyclePreviewOutcome> BuildAsync(
        RepositorySource source,
        GitSynchronizationState synchronization,
        GitPreviewIntent intent,
        GitPreviewInput input,
        IClientSessionHandle session,
        CancellationToken ct) => await BuildCoreAsync(
        source,
        synchronization,
        intent,
        input,
        intent is GitPreviewResourceChanges or GitPreviewRelocateSource
            ? GitLifecyclePreviewMode.ReconciliationDiscovery
            : GitLifecyclePreviewMode.ExplicitSelection,
        [],
        session,
        ct);

    public Task<BuildLifecyclePreviewOutcome>
        BuildReconciliationAsync(
            GitReconciliationPreviewRequest request,
            IClientSessionHandle session,
            CancellationToken ct) => BuildCoreAsync(
        request.Source,
        request.Synchronization,
        new GitPreviewResourceChanges(
            request.Source.Prune == GitPrunePolicy.Retain
                ? GitPreviewRemovalDisposition.Retain
                : GitPreviewRemovalDisposition.Remove),
        new GitPreviewRepositoryInput(request.Source.Repository, request.Snapshot),
        GitLifecyclePreviewMode.ReconciliationDiscovery,
        [],
        session,
        ct);

    private async Task<BuildLifecyclePreviewOutcome> BuildCoreAsync(
        RepositorySource source,
        GitSynchronizationState synchronization,
        GitPreviewIntent intent,
        GitPreviewInput input,
        GitLifecyclePreviewMode mode,
        IReadOnlyList<GitReplacementSelection> discoveredReplacements,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (intent is GitPreviewResourceChanges { Removal: GitPreviewRemovalDisposition.Retain } &&
            source.Prune != GitPrunePolicy.Retain)
            return Reject(new GitLifecycleRetainPolicyRequired());

        var owned = await inventory.Find(session, ManagedDeclarationFilters.SourceInventory(source.TenantId, source.Id))
            .ToListAsync(ct);
        var selected
            = new Dictionary<string, (GitResourceIdentity Resource, GitLifecycleAction Action, GitResourceIdentity?
                Replacement)>();
        var snapshot = (input as GitPreviewRepositoryInput)?.Snapshot;
        // Everything below reads the declarations of the snapshot, so an unreadable one refuses the plan here.
        if (snapshot?.Resources.FirstOrDefault(item => previewReferences.Restore(item) is null) is { } unreadable)
            return Reject(
                new StoredSnapshotInvalid(),
                new GitResourceIdentity(unreadable.Kind, unreadable.Name, unreadable.ResourceId));

        var desired = snapshot?.Resources.ToDictionary(item => (item.Kind, item.Name)) ?? [];

        switch (intent)
        {
            case GitPreviewDetachSource:
                foreach (var item in owned)
                    Select(Identity(item), GitLifecycleAction.Detach, null);
                break;
            case GitPreviewAdoption adoption:
                foreach (var item in adoption.Resources)
                {
                    if (!desired.ContainsKey((item.Kind, item.Name)))
                        return Reject(new DeclarationIdentityChanged(), item);
                    Select(item, GitLifecycleAction.Adopt, null);
                }

                break;
            case GitPreviewRemoval removal:
                foreach (var item in removal.Resources)
                {
                    if (desired.ContainsKey((item.Kind, item.Name)) || !owned.Any(owner => Identity(owner) == item))
                        return Reject(new DeclarationIdentityChanged(), item);
                    Select(item, GitLifecycleAction.Remove, null);
                }

                break;
            case GitPreviewReplacement replacement:
                foreach (var item in replacement.Resources)
                {
                    if (item.Original.Kind != item.DesiredKind || !desired.TryGetValue(
                            (item.DesiredKind, item.DesiredName),
                            out var next))
                        return Reject(new DeclarationIdentityChanged(), item.Original);
                    // The new resource takes its name only after the old one is gone. It would be missing if the name belongs to
                    // another resource of the source, also when the plan replaces that one too.
                    if (owned.FirstOrDefault(owner => owner.Materialization == GitResourceMaterialization.Created &&
                            owner.Kind == item.DesiredKind && owner.Name == item.DesiredName &&
                            owner.ResourceId != item.Original.ResourceId) is { } other)
                        return Reject(new GitLifecycleReplacementNameInUse(), Identity(other));
                    Select(
                        item.Original,
                        GitLifecycleAction.Replace,
                        new GitResourceIdentity(next.Kind, next.Name, next.ResourceId));
                }

                break;
            case GitPreviewResourceChanges or GitPreviewRelocateSource:
                var retain = intent is GitPreviewResourceChanges { Removal: GitPreviewRemovalDisposition.Retain } ||
                    (intent is GitPreviewRelocateSource && source.Prune == GitPrunePolicy.Retain);
                var missing = owned.Where(item => !desired.ContainsKey((item.Kind, item.Name))).ToArray();
                // A removal that is already running needs no second decision. A removal that depends on it adds it below.
                var started = await startedRemovals.FindAsync(
                    new GitSourceIdentity(source.TenantId, source.Id),
                    missing,
                    session,
                    ct);
                var deleting = started.Where(item => !item.Gone).Select(item => item.Resource).ToHashSet();
                foreach (var item in missing.Where(item => !deleting.Contains(Identity(item))))
                    Select(Identity(item), retain ? GitLifecycleAction.Retain : GitLifecycleAction.Remove, null);
                break;
        }

        foreach (var replacement in discoveredReplacements)
        {
            var next = desired[(replacement.DesiredKind, replacement.DesiredName)];
            var id = ObjectId.GenerateNewId().ToString();
            desired[(next.Kind, next.Name)] = next with { ResourceId = id };
            Select(replacement.Original, GitLifecycleAction.Replace, new GitResourceIdentity(next.Kind, next.Name, id));
        }

        if (mode == GitLifecyclePreviewMode.ReconciliationDiscovery)
            foreach (var item in desired.Values.ToArray())
                // Name lookup detects a conflict; only the reviewed concrete ID can be adopted.
                if (await TakenAsync(item) is { } taken)
                {
                    if (taken.Failure is not DeclarationAdoptionRequired)
                        return Reject(taken.Failure, taken.Resource);
                    desired[(item.Kind, item.Name)] = item with { ResourceId = taken.Resource.ResourceId };
                    Select(taken.Resource, GitLifecycleAction.Adopt, null);
                }

        // Before the search for users, because the same commit can remove the place that a resource leaves. A plan for chosen
        // resources never adds a replacement for a move, but the search adds the users of what it replaces.
        if (mode == GitLifecyclePreviewMode.ReconciliationDiscovery && await MovesAsync() is { } moved)
            return moved;

        var dependencySets = new Dictionary<(string Owner, GitResourceIdentity Target), GitPreviewDependencySet>();
        var inspected = new HashSet<string>(StringComparer.Ordinal);
        var blocking = new List<GitBlockingDependency>();
        GitResourceIdentity? unnamed = null;
        while (selected.Values.FirstOrDefault(item => !inspected.Contains(item.Resource.ResourceId)) is var pending &&
               pending.Resource is not null)
        {
            inspected.Add(pending.Resource.ResourceId);
            if (pending.Action is GitLifecycleAction.Detach or GitLifecycleAction.Adopt or GitLifecycleAction.Retain)
                continue;

            var lifecycleRead = await resources.ReadAsync(source.TenantId, pending.Resource, session, ct);
            if (lifecycleRead is DeclarationReadBlocked rejected)
            {
                if (blocking.Count > 0)
                    continue;
                return Reject(rejected.Failure, pending.Resource);
            }

            if (lifecycleRead is GitLifecycleResourceSnapshot { OwnedBy: not null })
                return Reject(new GitLifecycleUnsupported(), pending.Resource);

            var retainedBy = (lifecycleRead.Value as GitLifecycleResourceSnapshot)?.RetainedBy ?? [];
            var retainedByUnnamed = retainedBy.Count > 0;
            var sets = await resources.DependencySetsAsync(source.TenantId, pending.Resource, session, ct);
            foreach (var set in sets)
            {
                dependencySets[(set.Owner, set.Target)] = set;
                foreach (var dependency in set.Dependencies)
                {
                    var retains = retainedBy.Contains(dependency.Dependent.ResourceId, StringComparer.Ordinal);
                    // Only a user that leaves too is out of the way. The plan can also keep or adopt a user.
                    var chosen = selected.TryGetValue(dependency.Dependent.ResourceId, out var user);
                    if (!retains && chosen && user.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace)
                        continue;
                    var owner = await inventory.Find(
                            session,
                            ManagedDeclarationFilters.Resource(
                                source.TenantId,
                                dependency.Dependent.Kind,
                                dependency.Dependent.ResourceId))
                        .FirstOrDefaultAsync(ct);
                    // The rest of the plan is still inspected, so that one answer names everything that blocks it.
                    if (retains || chosen || owner?.SourceId != source.Id)
                    {
                        blocking.Add(
                            new GitBlockingDependency(
                                dependency.Dependent,
                                pending.Resource,
                                owner,
                                Kept: chosen && user.Action == GitLifecycleAction.Retain));
                        retainedByUnnamed &= !retains;
                        continue;
                    }

                    if (desired.TryGetValue((owner.Kind, owner.Name), out var next))
                    {
                        if (pending.Action != GitLifecycleAction.Replace)
                        {
                            blocking.Add(new GitBlockingDependency(dependency.Dependent, pending.Resource, owner));
                            continue;
                        }

                        var id = ObjectId.GenerateNewId().ToString();
                        desired[(owner.Kind, owner.Name)] = next with { ResourceId = id };
                        Select(
                            Identity(owner),
                            GitLifecycleAction.Replace,
                            new GitResourceIdentity(owner.Kind, owner.Name, id));
                    }
                    else
                    {
                        Select(Identity(owner), GitLifecycleAction.Remove, null);
                    }
                }
            }

            if (retainedByUnnamed)
                unnamed ??= pending.Resource;
        }

        if (blocking.Count > 0)
            return await resources.RetainedAsync(source, blocking, IsDeclared, session, ct);
        // The data of a resource that no contributor reports any more still keeps its host.
        if (unnamed is not null)
            return Reject(new GitLifecycleDependencyRetained(), unnamed);

        // A plan for chosen resources would remove the old ones and then fail to create one that exists. This comes after the
        // search, which knows better reasons, for example that a resource can never be adopted.
        if (mode == GitLifecyclePreviewMode.ExplicitSelection)
            foreach (var item in desired.Values.ToArray())
                if (await TakenAsync(item) is { } taken)
                    return Reject(taken.Failure, taken.Resource);

        // The search for users can replace a group or a scope that another resource moves into.
        if (await MovesAsync() is { } movedLater)
            return movedLater;

        if (snapshot is not null)
        {
            var byAddress = desired;
            snapshot = snapshot with
            {
                Resources = snapshot.Resources.Select(item => byAddress[(item.Kind, item.Name)]).ToImmutableArray(),
                Operations = snapshot.Operations
                    .Select(item => item with
                    {
                        ResourceId = byAddress[(item.Kind, item.Name)].ResourceId,
                    })
                    .ToImmutableArray(),
            };
            input = (GitPreviewRepositoryInput)input with { Snapshot = snapshot };
        }

        var pinned = new List<GitPreviewPinnedReference>();
        if (snapshot is not null)
        {
            var leaving = selected.Values
                .Where(item => item.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace)
                .ToDictionary(item => item.Resource.ResourceId, item => item.Resource);
            if (await PinReferencesAsync(source, snapshot, owned, leaving, pinned, session, ct) is { } refused)
                return refused;
        }

        if (snapshot is not null)
        {
            pinned.AddRange(await previewReferences.DerivedAsync(source.TenantId, snapshot, session, ct));
            foreach (var consumer in snapshot.Resources)
            {
                var resolved = await previewReferences.ResolveAsync(
                    source.TenantId,
                    snapshot,
                    consumer,
                    pinned,
                    session,
                    ct);
                if (resolved is DeclarationReadBlocked failed)
                    return Reject(
                        failed.Failure,
                        new GitResourceIdentity(consumer.Kind, consumer.Name, consumer.ResourceId));
                foreach (var reference in ((GitPreviewReferencesSnapshot)resolved.Value).References.Where(reference =>
                             reference.Version is not null || reference.State == GitPreviewReferenceState.Planned))
                {
                    if (snapshot.Resources.Any(item => item.Kind == reference.Address.Kind &&
                            item.Name == reference.Address.Name))
                        continue;
                    var persisted = GitLifecyclePreviewReferences.Persist(consumer.ResourceId, reference);
                    pinned.RemoveAll(item => item.ConsumerResourceId == consumer.ResourceId &&
                        item.Target.Kind == reference.Address.Kind && item.Target.Name == reference.Address.Name);
                    pinned.Add(persisted);
                }
            }
        }

        if (mode == GitLifecyclePreviewMode.ReconciliationDiscovery && snapshot is not null)
        {
            var replacements = new List<ManagedDeclaration>();
            foreach (var owner in owned.Where(owner => owner.Materialization == GitResourceMaterialization.Created &&
                         desired.ContainsKey((owner.Kind, owner.Name)) && !selected.ContainsKey(owner.ResourceId)))
            {
                var declaration = Restore(desired[(owner.Kind, owner.Name)]);
                var preview = await PreviewAdoptionAsync(
                    source.TenantId,
                    declaration,
                    Identity(owner),
                    pinned,
                    snapshot,
                    session,
                    ct);
                if (preview is DeclarationReadBlocked { Failure: DeclarationReplacementRequired } ||
                    (preview is GitLifecycleAdoptionPreview projected && !JsonElement.DeepEquals(
                        projected.Current.Projection.Identity,
                        projected.Desired.Identity)))
                    replacements.Add(owner);
                else if (preview is DeclarationReadBlocked blocked)
                    return Reject(blocked.Failure, Identity(owner));
            }

            if (replacements.Count > 0)
                return await ReplaceAsync(replacements);
        }

        var operations = new List<GitPreviewOperation>();
        foreach (var selectedItem in selected.Values
                     .OrderBy(item => item.Resource.Kind, StringComparer.Ordinal)
                     .ThenBy(item => item.Resource.Name, StringComparer.Ordinal))
        {
            var resource = selectedItem.Resource;
            var owner = await inventory.Find(
                    session,
                    ManagedDeclarationFilters.Resource(source.TenantId, resource.Kind, resource.ResourceId))
                .FirstOrDefaultAsync(ct);
            if ((owner is not null && (owner.SourceId != source.Id ||
                    (selectedItem.Action == GitLifecycleAction.Adopt &&
                        owner.Materialization == GitResourceMaterialization.Created))) ||
                (selectedItem.Action is GitLifecycleAction.Remove or GitLifecycleAction.Detach && owner is null))
                return Reject(new GitDeclarationOwnershipConflict(), resource);
            // The changes of a removal are recorded only for a resource with a source. Without that record the run would stop
            // after the removal.
            if (selectedItem.Action == GitLifecycleAction.Replace && owner is null)
                return Reject(new DeclarationAdoptionRequired(), resource);

            var read = await resources.ReadAsync(source.TenantId, resource, session, ct);
            if (read is DeclarationReadBlocked blocked)
                return Reject(blocked.Failure, resource);
            if (read is GitLifecycleResourceAbsent && selectedItem.Action == GitLifecycleAction.Adopt)
                return Reject(new DeclarationManagedResourceMissing(), resource);
            var current = read.Value as GitLifecycleResourceSnapshot;
            if (current?.OwnedBy is not null && selectedItem.Action == GitLifecycleAction.Adopt)
                return Reject(new GitLifecycleUnsupported(), resource);
            var changed = Array.Empty<string>();
            var expected = current is null ? null : GitLifecycleResources.Expected(resource, owner?.SourceId, current);
            if (selectedItem.Action == GitLifecycleAction.Adopt)
            {
                var declaration = Restore(desired[(resource.Kind, resource.Name)]);
                var preview = await PreviewAdoptionAsync(
                    source.TenantId,
                    declaration,
                    resource,
                    pinned,
                    snapshot!,
                    session,
                    ct);
                if (preview is DeclarationReadBlocked failed)
                    return Reject(failed.Failure, resource);
                var result = (GitLifecycleAdoptionPreview)preview.Value;
                if (!JsonElement.DeepEquals(result.Current.Projection.Identity, result.Desired.Identity) &&
                    providers.Find(resource.Kind) is not IDeclarativeResourceAdoptionProvider)
                    return Reject(new DeclarationReplacementRequired(), resource);
                expected = expected! with
                {
                    Versions = GitLifecyclePreviewReferences.Merge(
                        expected.Versions
                            .Concat(
                                result.Current.Version.Documents.Select(item =>
                                    new GitResourceVersion(item.DocumentId, item.Revision)))
                            .Concat(
                                result.Desired.Dependencies?.Documents.Select(item =>
                                    new GitResourceVersion(item.DocumentId, item.Revision)) ?? [])),
                };
                changed = DeclarationPlanValues.ChangedFields(new UpdateDeclarationPlan(result.Current, result.Desired))
                    .ToArray();
            }

            var warnings = Warnings(selectedItem.Action, current?.Protection)
                .Concat(await OwnerWarningsAsync(source.TenantId, resource, selectedItem.Action, changed, session, ct))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToImmutableArray();
            operations.Add(
                new GitPreviewOperation(
                    ActionId(resource),
                    resource,
                    selectedItem.Action,
                    expected,
                    selectedItem.Replacement,
                    [],
                    changed.ToImmutableArray(),
                    warnings,
                    current?.Protection ?? GitLifecycleProtection.ProtectedData,
                    selectedItem.Action is GitLifecycleAction.Remove or GitLifecycleAction.Replace
                        ? current?.Erasure
                        : null));
        }

        // The preview includes every desired operation that confirmation will authorize, not only deletions.
        foreach (var item in desired.Values
                     .OrderBy(item => item.Kind, StringComparer.Ordinal)
                     .ThenBy(item => item.Name, StringComparer.Ordinal))
        {
            if (selected.Values.Any(value => (value.Resource.Kind == item.Kind && value.Resource.Name == item.Name) ||
                    (value.Replacement is { } replacement && replacement.Kind == item.Kind &&
                        replacement.Name == item.Name)))
                continue;
            var resource = new GitResourceIdentity(item.Kind, item.Name, item.ResourceId);
            var owner = owned.SingleOrDefault(value => value.Kind == item.Kind && value.Name == item.Name);
            var read = await resources.ReadAsync(source.TenantId, resource, session, ct);
            if (read is DeclarationReadBlocked blocked)
                return Reject(blocked.Failure, resource);
            if (read is GitLifecycleResourceAbsent && owner?.Materialization == GitResourceMaterialization.Created)
                return Reject(new DeclarationManagedResourceMissing(), resource);
            if (owner is null && read is GitLifecycleResourceSnapshot)
                return Reject(new DeclarationAdoptionRequired(), resource);
            var changed = Array.Empty<string>();
            if (owner is not null && read is GitLifecycleResourceSnapshot)
            {
                var projected = await PreviewAdoptionAsync(
                    source.TenantId,
                    Restore(item),
                    resource,
                    pinned,
                    snapshot!,
                    session,
                    ct);
                if (projected is DeclarationReadBlocked failed)
                    return Reject(failed.Failure, resource);
                var preview = (GitLifecycleAdoptionPreview)projected.Value;
                if (!JsonElement.DeepEquals(preview.Current.Projection.Identity, preview.Desired.Identity))
                    return Reject(new DeclarationReplacementRequired(), resource);
                changed = DeclarationPlanValues
                    .ChangedFields(new UpdateDeclarationPlan(preview.Current, preview.Desired))
                    .ToArray();
            }

            operations.Add(
                new GitPreviewOperation(
                    ActionId(resource),
                    resource,
                    GitLifecycleAction.Apply,
                    read.Value is GitLifecycleResourceSnapshot current
                        ? GitLifecycleResources.Expected(resource, owner?.SourceId, current)
                        : null,
                    null,
                    [],
                    changed.ToImmutableArray(),
                    [
                        .. await OwnerWarningsAsync(
                            source.TenantId,
                            resource,
                            GitLifecycleAction.Apply,
                            changed,
                            session,
                            ct),
                    ],
                    read.Value is GitLifecycleResourceSnapshot existing
                        ? existing.Protection
                        : GitLifecycleProtection.ConfigurationOnly,
                    Erasure: null));
        }

        operations = WithErasureWarnings(operations);
        var allByResource = operations.ToDictionary(item => item.Resource.ResourceId);
        operations = operations.Select(operation => operation with
            {
                Dependencies = dependencySets.Values
                    .Where(set => set.Target == operation.Resource)
                    .SelectMany(set => set.Dependencies)
                    .Where(dependency => dependency.Order == GitLifecycleDependencyOrder.BeforeRemoval)
                    .Select(dependency => allByResource[dependency.Dependent.ResourceId].Id)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToImmutableArray(),
            })
            .ToList();
        var previewSource = new GitPreviewSourceStamp(
            new GitSourceIdentity(source.TenantId, source.Id),
            source.Revision,
            synchronization.InventoryRevision,
            input);
        if (operations.Count == 0 && intent is not (GitPreviewDetachSource or GitPreviewRelocateSource))
            return Reject(new GitLifecycleNoChanges());
        foreach (var operation in operations.ToArray())
        {
            var current = await previewReferences.PreconditionsAsync(
                new ReadGitPreviewPreconditions(previewSource, operation, pinned),
                session,
                ct);
            if (operation.Expected is not null && current is null)
                return Reject(new DeclarationPreconditionsChanged(), operation.Resource);
            operations[operations.IndexOf(operation)] = operation with { Expected = current };
        }

        if (!GitLifecycleRemovalGraph.IsAcyclic(operations, dependencySets.Values))
            return Reject(new GitLifecycleDependencyCycle());
        return new GitPreviewBuilt(
            GitOperationPreviewFactory.Create(
                ObjectId.GenerateNewId().ToString(),
                previewSource,
                intent,
                operations,
                clock.GetUtcNow().UtcDateTime,
                pinned,
                dependencySets.Values));

        void Select(
            GitResourceIdentity resource,
            GitLifecycleAction action,
            GitResourceIdentity? replacement) => selected[resource.ResourceId] = (resource, action, replacement);

        // Something else with a declared name. The plan can already decide to adopt the resource, but not to take a name that
        // another source reserved.
        async Task<GitTakenName?> TakenAsync(AcceptedDeclaration item) =>
            await names.FindTakenAsync(new GitSourceIdentity(source.TenantId, source.Id), item, session, ct) is
                { } taken &&
            (taken.Failure is not DeclarationAdoptionRequired || !selected.ContainsKey(item.ResourceId))
                ? taken
                : null;

        // Nothing can be in a group or a scope that this plan creates, so no provider is asked about the move.
        async Task<BuildLifecyclePreviewOutcome?> MovesAsync()
        {
            var planned = await PlannedAsync(source.TenantId, desired, owned, session, ct);
            foreach (var item in selected.Values.Where(item => item.Action == GitLifecycleAction.Adopt))
                if (MovesToPlanned(item.Resource))
                    return Reject(new GitLifecycleAdoptionPlacementNotCreated(), item.Resource);
            var owners = owned.Where(owner => owner.Materialization == GitResourceMaterialization.Created &&
                    desired.ContainsKey((owner.Kind, owner.Name)) && !selected.ContainsKey(owner.ResourceId) &&
                    MovesToPlanned(Identity(owner)))
                .ToArray();
            if (owners.Length == 0)
                return null;
            return mode == GitLifecyclePreviewMode.ReconciliationDiscovery
                ? await ReplaceAsync(owners)
                : Reject(new DeclarationReplacementRequired(), Identity(owners[0]));

            bool MovesToPlanned(GitResourceIdentity resource) => providers.Find(resource.Kind)!
                .Facts(Restore(desired[(resource.Kind, resource.Name)]).Spec)
                .Placement
                .Any(planned.Contains);
        }

        // A replacement changes what else has to go, so the plan is built again with it.
        Task<BuildLifecyclePreviewOutcome> ReplaceAsync(IEnumerable<ManagedDeclaration> owners) => BuildCoreAsync(
            source,
            synchronization,
            intent,
            input,
            mode,
            [
                .. discoveredReplacements,
                .. owners.Select(owner => new GitReplacementSelection(Identity(owner), owner.Kind, owner.Name)),
            ],
            session,
            ct);

        // An adopted user has a manifest too. A plan can replace the resource after the adoption, but never only remove it.
        bool IsDeclared(GitBlockingDependency item) => item.Owner is { } owner
            ? desired.ContainsKey((owner.Kind, owner.Name))
            : selected.TryGetValue(item.Dependent.ResourceId, out var user) &&
            user.Action == GitLifecycleAction.Adopt &&
            selected[item.Required.ResourceId].Action == GitLifecycleAction.Remove;
    }

    /// <summary>
    ///     The groups and scopes that the plan creates. One that the source created and that is gone is not planned: the
    ///     plan is refused for it.
    /// </summary>
    private async Task<HashSet<ResourceAddress>> PlannedAsync(
        string tenant,
        IReadOnlyDictionary<(string Kind, string Name), AcceptedDeclaration> desired,
        IReadOnlyCollection<ManagedDeclaration> owned,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var created = owned.Where(item => item.Materialization == GitResourceMaterialization.Created)
            .Select(Identity)
            .ToHashSet();
        var planned = new HashSet<ResourceAddress>();
        foreach (var address in desired.Values
                     .SelectMany(item => providers.Find(item.Kind)!.Facts(Restore(item).Spec).Placement)
                     .Distinct())
        {
            if (!desired.TryGetValue((address.Kind, address.Name), out var item))
                continue;
            var place = new GitResourceIdentity(item.Kind, item.Name, item.ResourceId);
            if (!created.Contains(place) &&
                await resources.ReadAsync(tenant, place, session, ct) is GitLifecycleResourceAbsent)
                planned.Add(address);
        }

        return planned;
    }

    private async Task<PreviewLifecycleAdoptionOutcome> PreviewAdoptionAsync(
        string tenant,
        CompiledDeclaration declaration,
        GitResourceIdentity resource,
        IReadOnlyList<GitPreviewPinnedReference> pinned,
        GitAcceptedSnapshot snapshot,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var provider = providers.Find(resource.Kind)!;
        var resolved = await previewReferences.ArgumentsAsync(
            tenant,
            snapshot,
            declaration,
            resource.ResourceId,
            pinned,
            session,
            ct);
        if (provider is IDeclarativeAdoptionPreviewProvider custom)
            return await custom.PreviewAdoptionAsync(
                new PreviewLifecycleAdoptionRequest(tenant, declaration, resource.ResourceId, resolved),
                session,
                ct);
        if (provider is not IDeclarativeResourcePlanningProvider planning)
            return new DeclarationReadBlocked(new GitLifecycleUnsupported());

        var current = await planning.ReadCurrentAsync(
            new ReadCurrentDeclarationRequest(tenant, declaration.Address),
            session,
            ct);
        var desired = await planning.ProjectDesiredAsync(
            new ProjectDesiredDeclarationRequest(tenant, declaration),
            session,
            ct);
        if (current is DeclarationReadBlocked blocked)
            return blocked;
        if (desired is DeclarationReadBlocked failed)
            return failed;
        if (current is not CurrentDeclaration found || found.ResourceId != resource.ResourceId)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());
        var projection = (DeclarationProjection)desired.Value;
        return JsonElement.DeepEquals(found.Projection.Identity, projection.Identity)
            ? new GitLifecycleAdoptionPreview(found, projection, [])
            : new DeclarationReadBlocked(new DeclarationReplacementRequired());
    }

    /// <summary>
    ///     Adds the references outside the snapshot. Refuses the first unavailable one, and those to a resource whose owner
    ///     is one of <paramref name="leaving" />, the resources that the plan removes or replaces.
    /// </summary>
    private async Task<GitPreviewRejected?> PinReferencesAsync(
        RepositorySource source,
        GitAcceptedSnapshot snapshot,
        IReadOnlyCollection<ManagedDeclaration> owned,
        IReadOnlyDictionary<string, GitResourceIdentity> leaving,
        List<GitPreviewPinnedReference> result,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var ownedByAddress = owned.ToDictionary(item => (item.Kind, item.Name));
        var blocking = new List<GitBlockingDependency>();
        var internalAddresses = snapshot.Resources.Select(item => (item.Kind, item.Name)).ToHashSet();
        foreach (var item in snapshot.Resources)
        {
            var declaration = Restore(item);
            var facts = providers.Find(item.Kind)!.Facts(declaration.Spec);
            var addresses = facts.References
                .Select(value => value.Target)
                .Concat(facts.Scope is { } scope ? [scope] : [])
                .Concat(declaration.Steps.SelectMany(step => step.Dependencies).Select(value => value.Resource))
                .Distinct();
            foreach (var address in addresses.Where(address =>
                         !internalAddresses.Contains((address.Kind, address.Name))))
            {
                var declared = ownedByAddress.GetValueOrDefault((item.Kind, item.Name));
                var consumer = declared?.ResourceId ?? item.ResourceId;
                var old = await references.Find(
                        session,
                        GitAcceptedReferenceFilters.Identity(
                            GitAcceptedReferenceFilters.Key(
                                new GitSourceIdentity(source.TenantId, source.Id),
                                consumer,
                                address.Kind,
                                address.Name)))
                    .FirstOrDefaultAsync(ct);
                var provider = providers.Find(address.Kind);
                var id = old?.Target.ResourceId ?? (provider is null
                    ? null
                    : await provider.ResolveAsync(
                        new ResolveDeclaredResourceRequest(source.TenantId, address.Name),
                        session,
                        ct));
                if (id is null)
                    return Unavailable();
                var resource = new GitResourceIdentity(address.Kind, address.Name, id);
                var read = await resources.ReadAsync(source.TenantId, resource, session, ct);
                if (read is not GitLifecycleResourceSnapshot found || await IsOwnerDeletingAsync(
                        source.TenantId,
                        found.OwnedBy,
                        owned,
                        session,
                        ct))
                    return Unavailable();
                if (found.OwnedBy is { } ownerId && leaving.TryGetValue(ownerId, out var target))
                    blocking.Add(
                        new GitBlockingDependency(
                            new GitResourceIdentity(item.Kind, item.Name, consumer),
                            target,
                            declared));
                result.Add(
                    new GitPreviewPinnedReference(
                        item.ResourceId,
                        resource,
                        found.Version
                            .Documents
                            .Select(version => new GitResourceVersion(version.DocumentId, version.Revision))
                            .ToImmutableArray(),
                        GitPreviewReferenceState.Existing));

                GitPreviewRejected Unavailable() => Reject(
                    new DeclarationReferenceUnavailable(address),
                    new GitResourceIdentity(item.Kind, item.Name, item.ResourceId));
            }
        }

        return blocking.Count == 0 ? null : await resources.RetainedAsync(source, blocking, _ => true, session, ct);
    }

    /// <summary>
    ///     Whether the owner of a resource belongs to the source and is already going away. The plan does not select such
    ///     an owner again. A resource whose owner is deleted elsewhere stays when somebody still uses it.
    /// </summary>
    private async Task<bool> IsOwnerDeletingAsync(
        string tenant,
        string? ownerId,
        IReadOnlyCollection<ManagedDeclaration> owned,
        IClientSessionHandle session,
        CancellationToken ct) => ownerId is not null &&
        owned.FirstOrDefault(item => item.ResourceId == ownerId) is { } owner &&
        await resources.ReadAsync(tenant, Identity(owner), session, ct) is GitLifecycleResourceAbsent
            or GitLifecycleResourceSnapshot { Presence: GitLifecyclePresence.Deleting };

    private CompiledDeclaration Restore(AcceptedDeclaration item) => previewReferences.Restore(item) ??
        throw new InvalidOperationException("The snapshot was not checked before its declarations were read.");

    /// <summary>
    ///     What the owner of the resource says about an action that removes, replaces or changes it. Leaving a resource as
    ///     it is needs no warning.
    /// </summary>
    private async Task<IReadOnlyList<string>> OwnerWarningsAsync(
        string tenant,
        GitResourceIdentity resource,
        GitLifecycleAction action,
        string[] changedFields,
        IClientSessionHandle session,
        CancellationToken ct) =>
        (action is GitLifecycleAction.Remove or GitLifecycleAction.Replace || changedFields.Length > 0) &&
        providers.Find(resource.Kind) is IDeclarativeLifecycleWarningProvider owner
            ? (await owner.ReadLifecycleWarningsAsync(
                new ReadLifecycleWarningsRequest(tenant, resource.ResourceId, action, [.. changedFields]),
                session,
                ct)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray()
            : [];

    /// <summary>
    ///     A run finishes every removal before it creates or changes anything, so one resource whose data is kept can stop
    ///     the rest of its plan for days.
    /// </summary>
    private static List<GitPreviewOperation> WithErasureWarnings(IReadOnlyCollection<GitPreviewOperation> operations)
    {
        var later = operations.Where(item => item.Action switch
            {
                GitLifecycleAction.Replace => true,
                GitLifecycleAction.Apply => item.Expected is null || item.ChangedFields.Length > 0,
                GitLifecycleAction.Adopt => item.ChangedFields.Length > 0,
                _ => false,
            })
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        return operations.Select(item => item.Erasure is null
                ? item
                : item with
                {
                    Warnings =
                    [
                        .. item.Warnings
                            .Concat(Waits(item).Select(warning => warning.ToString()))
                            .Order(StringComparer.Ordinal),
                    ],
                })
            .ToList();

        IEnumerable<PreviewWarning> Waits(GitPreviewOperation item)
        {
            if (item.Action == GitLifecycleAction.Replace)
                yield return PreviewWarning.ReplacementWaitsForErasure;
            if (later.Any(id => id != item.Id))
                yield return PreviewWarning.PlanWaitsForErasure;
        }
    }

    private static ImmutableArray<string> Warnings(GitLifecycleAction action, GitLifecycleProtection? protection)
    {
        var warnings = new HashSet<PreviewWarning>();
        if (action == GitLifecycleAction.Replace)
            warnings.UnionWith(
            [
                PreviewWarning.IdentityWillChange, PreviewWarning.Downtime,
                PreviewWarning.NoAutomaticDataMigration,
            ]);
        if (action is GitLifecycleAction.Remove or GitLifecycleAction.Replace &&
            protection == GitLifecycleProtection.ProtectedData)
            warnings.UnionWith(
            [
                PreviewWarning.ProtectedData, PreviewWarning.DataMayBeLost,
                PreviewWarning.NoAutomaticDataMigration,
            ]);
        return warnings.Select(item => item.ToString()).Order(StringComparer.Ordinal).ToImmutableArray();
    }

    private static string ActionId(GitResourceIdentity resource) => $"{resource.Kind}/{resource.ResourceId}";

    private static GitResourceIdentity Identity(ManagedDeclaration item) => new(item.Kind, item.Name, item.ResourceId);

    private static GitPreviewRejected Reject(IDeclarationFailure failure, GitResourceIdentity? resource = null) =>
        new(failure, resource);

    private enum PreviewWarning
    {
        ProtectedData,
        DataMayBeLost,
        NoAutomaticDataMigration,
        IdentityWillChange,
        Downtime,
        ReplacementWaitsForErasure,
        PlanWaitsForErasure,
    }
}
