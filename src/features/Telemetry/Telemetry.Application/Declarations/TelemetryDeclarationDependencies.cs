// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>
///     What must go before a destination or a service. Every user of a destination blocks its removal. A service is
///     blocked only by a binding from a manifest: its own cleanup removes a binding made through the API.
/// </summary>
internal sealed class TelemetryDeclarationDependencies(
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryGroupDefault> groupDefaults,
    BindableTelemetryResources bindable,
    TelemetryDestinationReferences destinations,
    FenceRegisteredResource fenceService
) : IDeclarativeLifecycleDependencyProvider
{
    /// <summary>Not a manifest kind. No source can own a group default, so it always blocks the removal.</summary>
    private const string GroupDefaultKind = "TelemetryGroupDefault";

    public string DependencyOwner => "Telemetry";

    public async Task<IReadOnlyList<GitLifecycleDependency>> ReadDependenciesAsync(
        ReadLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var resourceId = request.Resource.ResourceId;
        if (request.Resource.Address.Kind == TelemetryDeclarationKinds.Destination)
        {
            var users = await bindings
                .Find(session, TelemetryBindingFilters.ToDestination(request.TenantId, resourceId))
                .SortBy(binding => binding.Id)
                .ToListAsync(ct);
            var defaults = await groupDefaults
                .Find(session, TelemetryGroupDefaultFilters.ToDestination(request.TenantId, resourceId))
                .SortBy(groupDefault => groupDefault.Id)
                .ToListAsync(ct);
            return
            [
                .. users.Select(binding => Dependency(request, binding)),
                .. defaults.Select(groupDefault => Dependency(
                    request,
                    new ResourceAddress(GroupDefaultKind, groupDefault.Id),
                    groupDefault.Id,
                    groupDefault.Revision)),
            ];
        }

        if (bindable.FindByKind(request.Resource.Address.Kind) is not { } type)
            return [];

        var own = await bindings.Find(
                session,
                TelemetryBindingFilters.ForResource(request.TenantId, type.Value, resourceId))
            .FirstOrDefaultAsync(ct);
        return own?.DeclarationName is null ? [] : [Dependency(request, own)];
    }

    public async Task<FenceDeclarationOutcome> FenceDependenciesAsync(
        FenceLifecycleDependenciesRequest request,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var current = await ReadDependenciesAsync(
            new ReadLifecycleDependenciesRequest(request.TenantId, request.Resource),
            session,
            ct);
        if (current.Count != request.Expected.Count || current.Any(item => !request.Expected.Any(expected =>
                expected.Dependent == item.Dependent && expected.Target == item.Target &&
                expected.Version.Documents.SequenceEqual(item.Version.Documents))))
            return new DeclarationPreconditionsChanged();

        // A new binding writes to its destination and its service, so these fences also protect an empty set.
        if (request.Resource.Address.Kind == TelemetryDeclarationKinds.Destination)
            await destinations.FenceAsync(request.TenantId, request.Resource.ResourceId, session, ct);
        else if (bindable.FindByKind(request.Resource.Address.Kind) is { } type)
            await fenceService(
                new FenceRegisteredResourceRequest(request.TenantId, type, request.Resource.ResourceId),
                session,
                ct);
        return new DeclarationFenced();
    }

    private static GitLifecycleDependency
        Dependency(ReadLifecycleDependenciesRequest request, TelemetryBinding binding) => Dependency(
        request,
        new ResourceAddress(TelemetryDeclarationKinds.Binding, binding.DeclarationName ?? binding.Id),
        binding.Id,
        binding.Revision);

    private static GitLifecycleDependency Dependency(
        ReadLifecycleDependenciesRequest request,
        ResourceAddress dependent,
        string dependentId,
        long revision) => new(
        new GitLifecycleResourceReference(dependent, dependentId),
        request.Resource,
        new DeclarationVersionToken(
        [
            new DeclarationDocumentVersion(DeclarationVersionKeys.Resource(dependent.Kind, dependentId), revision),
        ]));
}
