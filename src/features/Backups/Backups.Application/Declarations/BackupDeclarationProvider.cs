// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Declarations;

internal sealed record BackupDeclarationRead(
    string TenantId,
    CompiledDeclaration Declaration,
    GitOperationInput? Operation,
    IReadOnlyList<GitPreviewResolvedReference>? Preview,
    IGitOpsMutations Git,
    IClientSessionHandle Session,
    CancellationToken CancellationToken,
    bool Adopts = false
)
{
    /// <summary>Whether the plan under review creates the resource, so that nothing is stored for it yet.</summary>
    public bool IsPlanned(ResourceAddress address) =>
        Preview?.Any(item => item.Address == address && item.State == GitPreviewReferenceState.Planned) == true;

    public Task<string?> ResolveAsync(ResourceAddress address)
    {
        if (Preview is not null)
            return Task.FromResult(Preview.SingleOrDefault(item => item.Address == address)?.ResourceId);
        return Operation is null
            ? Git.ResolveAsync(new(TenantId, address), Session, CancellationToken)
            : Git.ResolveAcceptedAsync(
                new(Operation.Context, Operation.ResourceId, address),
                Session,
                CancellationToken);
    }
}

internal sealed record ResolvedBackupDeclaration<T>(
    T Input,
    DeclarationProjection Projection
);

internal union ResolveBackupDeclarationOutcome<T>(ResolvedBackupDeclaration<T>, BackupDeclarationFailure);

/// <summary>The command that brings a resource to its declaration, or why the declaration cannot be applied.</summary>
internal union BackupDeclarationCommand(IMediatorRequest<BackupCommandOutcome>, BackupDeclarationFailure);

internal abstract class BackupDeclarationProvider<T, TInput>(
    IMongoCollection<T> documents,
    IGitOpsMutations git,
    IGitOperationCommands commands,
    IMediator mediator,
    MongoRunTransaction transactions
) : ITransactionalDeclarativeResourceProvider, IDeclarativeAdoptionPreviewProvider,
    IDeclarativeResourceLifecycleProvider
    where T : class, IBackupConfigurationDocument
{
    public abstract string Kind { get; }
    public int MaximumNameLength => BackupName.MaximumLength;
    public abstract JsonElement NormalizeAndValidate(JsonElement spec);
    public abstract DeclarationFacts Facts(JsonElement spec);
    public abstract IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec);
    protected abstract DeclarationProjection Project(T entity);

    protected abstract Task<ResolveBackupDeclarationOutcome<TInput>> ResolveAsync(
        BackupDeclarationRead read,
        bool fence);

    /// <summary>The command for a declaration with the IDs that Git accepted; <paramref name="current" /> exists already.</summary>
    protected abstract BackupDeclarationCommand Command(
        GitOperation operation,
        TInput input,
        T? current);

    /// <summary>The command that removes <paramref name="current" />, and the answer after it.</summary>
    protected abstract IMediatorRequest<BackupCommandOutcome> Removal(T current);

    protected abstract RemoveLifecycleResourceOutcome Removed { get; }

    protected abstract UpdateDefinition<T> PlanningFence { get; }
    protected virtual bool Deleting(T entity) => false;
    protected abstract GitLifecycleProtection Protection { get; }

    private DeclarationDocumentVersion Version(T entity) => new(
        DeclarationVersionKeys.Resource(Kind, entity.Id),
        entity.Revision);

    private Task<T?> ByIdAsync(
        string tenant,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) => documents.Find(session, BackupsFilters<T>.ById(tenant, id)).SingleOrDefaultAsync(ct)!;

    public string DescribeFailure(IDeclarationFailure failure)
    {
        if (failure is not BackupDeclarationFailure declared)
            throw new ArgumentException("The failure belongs to another declaration provider.", nameof(failure));
        return declared switch
        {
            BackupDeclarationReferenceUnavailable => "backup-declaration-reference-unavailable",
            BackupDeclarationDestinationElsewhere => "destination-in-another-scope",
            BackupDeclarationDestinationNotCreated => "destination-not-created",
            BackupDeclarationDestinationNameExists => "destination-name-exists",
            BackupDeclarationScopeUnavailable => "scope-unavailable",
            BackupDeclarationRegistrationConflict => "registration-conflict",
            BackupDeclarationDestinationIdentityImmutable => "destination-identity-immutable",
            BackupDeclarationDestinationInUse => "destination-in-use",
            BackupDeclarationDestinationCleanupPending => "destination-cleanup-pending",
            BackupDeclarationSourceUnavailable => "source-unavailable",
            BackupDeclarationSourceUnsupported => "unsupported-provider",
            BackupDeclarationSourcePlacementUnavailable => "placement-unavailable",
            BackupDeclarationSourceRevisionChanged => "source-revision-changed",
            BackupDeclarationDestinationPlacementUnavailable => "destination-placement-unavailable",
            BackupDeclarationRetentionInvalid => "backup-positive-retention-required",
            BackupDeclarationDestinationUnavailable => "destination-unavailable",
            BackupDeclarationPolicyNameExists => "policy-name-exists",
            BackupDeclarationSourcePolicyExists => "source-policy-exists",
            BackupDeclarationPolicyIdentityImmutable => "policy-identity-immutable",
            BackupDeclarationPolicyStopping => "policy-stopping",
        };
    }

    public async Task<string?> ResolveAsync(
        ResolveDeclaredResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) =>
        (await documents.Find(session, BackupConfigurationFilters<T>.ByName(request.TenantId, request.Name))
            .SingleOrDefaultAsync(ct))?.Id;

    public async Task<ReadCurrentDeclarationOutcome> ReadCurrentAsync(
        ReadCurrentDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = request.Operation is { } operation
            ? await ByIdAsync(request.TenantId, operation.ResourceId, session, ct)
            : null;
        current ??= await documents.Find(
                session,
                BackupConfigurationFilters<T>.ByName(request.TenantId, request.Address.Name))
            .SingleOrDefaultAsync(ct);
        if (current is null)
            return new CurrentDeclarationMissing();
        if (current.Name != request.Address.Name || Deleting(current))
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());
        return new CurrentDeclaration(
            current.Id,
            new([Version(current)]),
            Project(current),
            DeclarationConfigurationState.Configured);
    }

    public async Task<ProjectDesiredDeclarationOutcome> ProjectDesiredAsync(
        ProjectDesiredDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        return await ResolveAsync(
                new(request.TenantId, request.Declaration, request.Operation, null, git, session, ct),
                false) switch
            {
                ResolvedBackupDeclaration<TInput> desired => desired.Projection,
                BackupDeclarationFailure failure => new DeclarationReadBlocked(failure),
            };
    }

    public async Task<PreviewLifecycleAdoptionOutcome> PreviewAdoptionAsync(
        PreviewLifecycleAdoptionRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await ReadCurrentAsync(new(request.TenantId, request.Declaration.Address), session, ct);
        if (current is not CurrentDeclaration found || found.ResourceId != request.ResourceId)
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());
        // Plans preview an adoption and a change in the same way. Only a resource without a source is adopted.
        var adopts = await git.AuthorizeAsync(new(request.TenantId, Kind, request.ResourceId), session, ct);
        return await ResolveAsync(
                new(request.TenantId, request.Declaration, null, request.References, git, session, ct, adopts),
                false) switch
            {
                ResolvedBackupDeclaration<TInput> desired => new GitLifecycleAdoptionPreview(
                    found,
                    desired.Projection,
                    request.References),
                BackupDeclarationFailure failure => new DeclarationReadBlocked(failure),
            };
    }

    public async Task<FenceDeclarationOutcome> FenceAsync(
        FenceDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var op = request.Operation;
        var resolved = await ResolveAsync(new(op.Context.TenantId, op.Declaration, op, null, git, session, ct), true);
        if (resolved is not ResolvedBackupDeclaration<TInput> desired ||
            desired.Projection.Dependencies?.Documents.Any(v => !request.Expected.Documents.Contains(v)) == true)
            return new DeclarationPreconditionsChanged();
        var key = DeclarationVersionKeys.Resource(Kind, op.ResourceId);
        var expected = request.Expected.Documents.SingleOrDefault(item => item.DocumentId == key);
        if (expected is null)
        {
            if (await ByIdAsync(op.Context.TenantId, op.ResourceId, session, ct) is not null)
                return new DeclarationPreconditionsChanged();
        }
        else
        {
            var result = await documents.UpdateOneAsync(
                session,
                BackupConfigurationFilters<T>.AtRevision(op.Context.TenantId, op.ResourceId, expected.Revision),
                PlanningFence,
                cancellationToken: ct);
            if (result.ModifiedCount != 1)
                return new DeclarationPreconditionsChanged();
        }

        return new DeclarationFenced();
    }

    /// <summary>
    ///     Sends the command with the IDs that Git accepted for the names. The command decides and writes, and its
    ///     transaction repeats the checks of the plan.
    /// </summary>
    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) => commands.RunAsync(
        operation,
        token => SendAsync(operation, token),
        ct);

    private async Task<GitOperationResult> SendAsync(GitOperation operation, CancellationToken ct) =>
        await transactions.InvokeOutcomeAsync<BackupDeclarationCommand>(
                async (tx, token) => tx.Commit(await ReadCommandAsync(operation, tx.Session, token)),
                ct) switch
            {
                IMediatorRequest<BackupCommandOutcome> command => BackupGitResults.Applied(
                    operation,
                    await mediator.Send(command, ct)),
                BackupDeclarationFailure failure => new GitOperationResult(operation.ResourceId, failure),
            };

    private async Task<BackupDeclarationCommand> ReadCommandAsync(
        GitOperation operation,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var tenantId = operation.Context.TenantId;
        return await ResolveAsync(
                new(tenantId, operation.Declaration, operation.Input, null, git, session, ct),
                false) switch
            {
                ResolvedBackupDeclaration<TInput> desired => Command(
                    operation,
                    desired.Input,
                    await ByIdAsync(tenantId, operation.ResourceId, session, ct)),
                BackupDeclarationFailure failure => failure,
            };
    }

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var entity = await ByIdAsync(request.TenantId, request.Resource.ResourceId, session, ct);
        if (entity is null)
            return new GitLifecycleResourceAbsent();
        if (request.Resource.Address != new ResourceAddress(Kind, entity.Name))
            return new DeclarationReadBlocked(new DeclarationIdentityChanged());
        return new GitLifecycleResourceSnapshot(
            request.Resource,
            new([Version(entity)]),
            Deleting(entity) ? GitLifecyclePresence.Deleting : GitLifecyclePresence.Active,
            Protection,
            GitLifecycleVersionSemantics.ManagedConfiguration);
    }

    public async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var tenantId = request.Authority.TenantId;
        var read = await ReadLifecycleAsync(new(tenantId, request.Resource), session, ct);
        if (read is GitLifecycleResourceAbsent)
            return new GitLifecycleResourceRemoved();
        if (read is DeclarationReadBlocked blocked)
            return blocked;
        var version = ((GitLifecycleResourceSnapshot)read.Value).Version.Documents.Single();
        if (!request.Expected.Documents.Contains(version))
            return new DeclarationPreconditionsChanged();

        var current = await documents.Find(session, BackupsFilters<T>.ById(tenantId, request.Resource.ResourceId))
            .SingleAsync(ct);
        return await mediator.Send(Removal(current), ct) switch
        {
            BackupCommandOutcome outcome => outcome switch
            {
                BackupSaved => Removed,
                BackupCommandError error => BackupGitResults.RemovalRefused(error),
            },
            // The removal's actor covers exactly this command, so the pipeline has no reason to refuse it.
            PipelineRejected => new DeclarationReadBlocked(new GitLifecycleUnsupported()),
        };
    }
}
