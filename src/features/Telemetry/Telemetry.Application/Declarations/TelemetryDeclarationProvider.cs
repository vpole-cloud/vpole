// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>What a declaration provider needs to know about a stored document.</summary>
internal sealed record StoredTelemetryDeclaration(
    string Id,
    string? Name,
    long Revision,
    DeclarationProjection Projection
);

/// <summary>
///     A planned change of one resource. The run validated the plan again when its transaction started, so the IDs in
///     <see cref="Desired" /> are the accepted ones. <see cref="ExpectedRevision" /> is 0 for a new resource.
/// </summary>
internal sealed record PlannedTelemetryChange(
    GitOperation Operation,
    DeclarationProjection Desired,
    long ExpectedRevision
)
{
    public string TenantId => Operation.Context.TenantId;
    public string Name => Operation.Declaration.Address.Name;

    public GitOperationResult Changed() => new(Operation.ResourceId, Changed: true);
    public GitOperationResult Failed(IDeclarationFailure failure) => new(Operation.ResourceId, failure);
}

/// <summary>
///     The parts that both Telemetry kinds share. The mutations run in the scope of a Git actor and use the same writes
///     as the API, so <see cref="IActorTransaction" /> performs the Git checks and stores the receipt.
/// </summary>
internal abstract class TelemetryDeclarationProvider<T>(
    IGitOperationCommands commands
) : ITransactionalDeclarativeResourceProvider, IDeclarativeAdoptionPreviewProvider,
    IDeclarativeResourceLifecycleProvider
    where T : class
{
    public abstract string Kind { get; }

    public abstract JsonElement NormalizeAndValidate(JsonElement spec);

    public abstract DeclarationFacts Facts(JsonElement spec);

    public abstract IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec);

    protected abstract Task<T?> FindByIdAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct);

    protected abstract Task<T?> FindByNameAsync(
        string tenantId,
        string name,
        IClientSessionHandle session,
        CancellationToken ct);

    protected abstract StoredTelemetryDeclaration Describe(T entity);

    protected abstract Task<ProjectDesiredDeclarationOutcome> ProjectAsync(
        TelemetryDeclarationRead read,
        CancellationToken ct);

    /// <summary>Writes to everything the operation relies on; false when any of it changed or is gone.</summary>
    protected abstract Task<bool> FenceAsync(
        TelemetryDeclarationRead read,
        DeclarationProjection desired,
        T? current,
        CancellationToken ct);

    protected abstract Task<GitOperationResult> ApplyAsync(PlannedTelemetryChange change, CancellationToken ct);

    /// <summary>Removes the resource in the lifecycle executor's transaction, which the writes of this scope join.</summary>
    protected abstract Task<RemoveLifecycleResourceOutcome> RemoveAsync(T current, CancellationToken ct);

    public string DescribeFailure(IDeclarationFailure failure) => TelemetryDeclarationFailure.Describe(failure);

    public async Task<string?> ResolveAsync(
        ResolveDeclaredResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) =>
        await FindByNameAsync(request.TenantId, request.Name, session, ct) is { } found ? Describe(found).Id : null;

    public async Task<ReadCurrentDeclarationOutcome> ReadCurrentAsync(
        ReadCurrentDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = request.Operation is { } operation
            ? await FindByIdAsync(request.TenantId, operation.ResourceId, session, ct)
            : null;
        current ??= await FindByNameAsync(request.TenantId, request.Address.Name, session, ct);
        if (current is null)
            return new CurrentDeclarationMissing();

        var stored = Describe(current);
        return stored.Name == request.Address.Name
            ? new CurrentDeclaration(
                stored.Id,
                Version(stored),
                stored.Projection,
                DeclarationConfigurationState.Configured)
            : new DeclarationReadBlocked(new DeclarationIdentityChanged());
    }

    public Task<ProjectDesiredDeclarationOutcome> ProjectDesiredAsync(
        ProjectDesiredDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => ProjectAsync(
        new TelemetryDeclarationRead(request.TenantId, request.Declaration, request.Operation, null, session),
        ct);

    public async Task<PreviewLifecycleAdoptionOutcome> PreviewAdoptionAsync(
        PreviewLifecycleAdoptionRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await ReadCurrentAsync(
            new ReadCurrentDeclarationRequest(request.TenantId, request.Declaration.Address),
            session,
            ct);
        if (current is not CurrentDeclaration found || found.ResourceId != request.ResourceId)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());

        return await ProjectAsync(
                new TelemetryDeclarationRead(
                    request.TenantId,
                    request.Declaration,
                    null,
                    request.References,
                    session),
                ct) switch
            {
                DeclarationProjection desired => new GitLifecycleAdoptionPreview(found, desired, request.References),
                DeclarationReadBlocked blocked => blocked,
            };
    }

    public async Task<FenceDeclarationOutcome> FenceAsync(
        FenceDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var operation = request.Operation;
        var read = new TelemetryDeclarationRead(
            operation.Context.TenantId,
            operation.Declaration,
            operation,
            null,
            session);
        if (await ProjectAsync(read, ct) is not DeclarationProjection desired ||
            desired.Dependencies?.Documents.All(request.Expected.Documents.Contains) == false)
            return new DeclarationPreconditionsChanged();

        var current = await FindByIdAsync(read.TenantId, operation.ResourceId, session, ct);
        var key = DeclarationVersionKeys.Resource(Kind, operation.ResourceId);
        var expected = request.Expected.Documents.SingleOrDefault(item => item.DocumentId == key)?.Revision;
        return expected == (current is null ? null : Describe(current).Revision) &&
            await FenceAsync(read, desired, current, ct)
                ? new DeclarationFenced()
                : new DeclarationPreconditionsChanged();
    }

    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) => commands.RunAsync(
        operation,
        token => ApplyAsync(Change(operation), token),
        ct);

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (await FindByIdAsync(request.TenantId, request.Resource.ResourceId, session, ct) is not { } current)
            return new GitLifecycleResourceAbsent();

        var stored = Describe(current);
        return request.Resource.Address == new ResourceAddress(Kind, stored.Name ?? "")
            ? new GitLifecycleResourceSnapshot(
                request.Resource,
                Version(stored),
                GitLifecyclePresence.Active,
                GitLifecycleProtection.ConfigurationOnly,
                GitLifecycleVersionSemantics.ManagedConfiguration)
            : new DeclarationReadBlocked(new DeclarationIdentityChanged());
    }

    public async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (await FindByIdAsync(request.Authority.TenantId, request.Resource.ResourceId, session, ct) is not
            { } current)
            return new GitLifecycleResourceRemoved();

        return Version(Describe(current)).Documents.All(request.Expected.Documents.Contains)
            ? await RemoveAsync(current, ct)
            : new DeclarationPreconditionsChanged();
    }

    protected static DeclarationReadBlocked Blocked(IDeclarationFailure failure) => new(failure);

    /// <summary>Git declined an operation: the actor knows whether it is stale, blocked or already applied.</summary>
    protected static GitOperationResult Declined(ActorDeclined declined) => ((GitActorDeclined)declined).Result;

    /// <summary>Only a missing approval or a lost lease declines a removal.</summary>
    protected static RemoveLifecycleResourceOutcome RemovalDeclined(ActorDeclined declined) =>
        Declined(declined).Failure is StaleGitExecution stale
            ? stale
            : throw new InvalidOperationException("A Git removal was declined for an unknown reason.");

    private DeclarationVersionToken Version(StoredTelemetryDeclaration stored) => new(
        [new DeclarationDocumentVersion(DeclarationVersionKeys.Resource(Kind, stored.Id), stored.Revision)]);

    private static PlannedTelemetryChange Change(GitOperation operation) => operation.Plan.Decision switch
    {
        CreateDeclarationPlan create => new PlannedTelemetryChange(operation, create.Desired, 0),
        UpdateDeclarationPlan update => new PlannedTelemetryChange(
            operation,
            update.Desired,
            update.Current.Version.Documents.Single().Revision),
        // The run stores the result of every other plan without asking the provider.
        NoOpDeclarationPlan or BlockedDeclarationPlan or AdoptionDeclarationPlan or ReplacementDeclarationPlan
            or RemovalDeclarationPlan => throw new InvalidOperationException("Only a planned change can be applied."),
    };
}
