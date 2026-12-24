// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Declarations;

internal sealed class DeclarativeSeaweedFSProvider(
    IMongoCollection<SeaweedFSService> resources,
    SeaweedFSDeclarationPlanner planner,
    SeaweedFSDeclarationReferences references,
    SeaweedFSDeclarationExecution execution,
    SeaweedFSDeclarationAdoption adoption,
    SeaweedFSDeclarationLifecycle lifecycle
) : ITransactionalDeclarativeResourceProvider, IDeclarativeReferencePreparation, IDeclarativeResourceLifecycleProvider,
    IDeclarativeLifecycleDependencyProvider, IDeclarativeRegisteredResourceProvider,
    IDeclarativeAdoptionPreviewProvider, IDeclarativePreviewReferenceProvider, IDeclarativeLifecycleWarningProvider
{
    public const string ResourceKind = SeaweedFSDeclarations.Kind;

    public Task<PreviewLifecycleAdoptionOutcome> PreviewAdoptionAsync(
        PreviewLifecycleAdoptionRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => adoption.PreviewAdoptionAsync(request, session, ct);

    public string DependencyOwner => "SeaweedFS";

    public Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => lifecycle.ReadDependenciesAsync(request, session, ct);

    public Task<FenceDeclarationOutcome> FenceDependenciesAsync(
        FenceLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => lifecycle.FenceDependenciesAsync(request, session, ct);

    public Task<IReadOnlyList<string>> ReadLifecycleWarningsAsync(
        ReadLifecycleWarningsRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => lifecycle.ReadLifecycleWarningsAsync(request, session, ct);

    public Task<ReadPreviewReferencesOutcome> ReadPreviewReferencesAsync(
        ReadPreviewReferencesRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => references.ReadPreviewReferencesAsync(request, session, ct);

    public Task<PrepareDeclarationReferencesOutcome> PrepareReferencesAsync(
        GitOperationInput operation,
        CancellationToken ct) => references.PrepareReferencesAsync(operation, ct);

    public ResourceTypeId ResourceType => SeaweedFSResourceDeployment.ResourceType;

    public Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => lifecycle.ReadLifecycleAsync(request, session, ct);

    public Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => lifecycle.RemoveAsync(request, session, ct);

    public string Kind => ResourceKind;
    public int MaximumNameLength => SeaweedFSName.MaximumLength;

    public string DescribeFailure(IDeclarationFailure failure) => SeaweedFSDeclarations.DescribeFailure(failure);
    public JsonElement NormalizeAndValidate(JsonElement spec) => SeaweedFSDeclarations.NormalizeAndValidate(spec);
    public DeclarationFacts Facts(JsonElement spec) => SeaweedFSDeclarations.Facts(spec);

    public IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec) =>
        SeaweedFSDeclarations.Steps(address, spec);

    public async Task<string?> ResolveAsync(
        ResolveDeclaredResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => (await resources.Find(session, SeaweedFSFilters.ByName(request.TenantId, request.Name))
        .FirstOrDefaultAsync(ct))?.Id;

    public Task<ReadCurrentDeclarationOutcome> ReadCurrentAsync(
        ReadCurrentDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => planner.ReadCurrentAsync(request, session, ct);

    public Task<ProjectDesiredDeclarationOutcome> ProjectDesiredAsync(
        ProjectDesiredDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => planner.ProjectDesiredAsync(request, session, ct);

    public Task<FenceDeclarationOutcome> FenceAsync(
        FenceDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => planner.FenceAsync(request, session, ct);

    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) =>
        execution.ApplyAsync(operation, ct);
}
