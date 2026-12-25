// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Multitenancy.Primitives;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>Bindable and other resource types of no feature; only the resource registry knows its resources.</summary>
internal sealed record TestTelemetryService(
    string Id,
    string TenantId
) : ITenantOwned
{
    public const string Bindable = "pole/test-telemetry-service";
    public const string BindableWithSettings = "pole/test-telemetry-settings";
    public const string Unbindable = "pole/test-telemetry-other";

    public static readonly TelemetryMetricsEndpoint Endpoint = new("exporter", "metrics", 9100, "/metrics");

    public static BindableTelemetryResource Resource { get; } = new(
        ResourceTypeId.Create(Bindable),
        "TestService",
        new TelemetrySources(new NamedContainerLogs(["service"]), new FixedMetricsEndpoints([Endpoint]), false));

    public static BindableTelemetryResource PerResource { get; } = new(
        ResourceTypeId.Create(BindableWithSettings),
        "TestServiceWithSettings",
        new TelemetrySources(new EveryContainerLogs(), new MetricsEndpointsPerResource(), true));

    public static ResourceNotFoundProblem NotFound { get; } = new(
        "test-telemetry-service.not-found",
        "Test service not found",
        "resourceId");
}

/// <summary>The settings that the owner of the type would store. It knows every ID that it is asked for.</summary>
internal sealed class TestMetricsSettings : ITelemetryMetricsEndpointProvider
{
    public Dictionary<string, TelemetryMetricsEndpoint> Endpoints { get; } = new(StringComparer.Ordinal);

    public ResourceTypeId ResourceType => TestTelemetryService.PerResource.ResourceType;

    public Task<IReadOnlyDictionary<string, ImmutableArray<TelemetryMetricsEndpoint>>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, ImmutableArray<TelemetryMetricsEndpoint>>>(
            resourceIds.ToDictionary(
                id => id,
                id => Endpoints.TryGetValue(id, out var endpoint)
                    ? ImmutableArray.Create(endpoint)
                    : [],
                StringComparer.Ordinal));
}

internal sealed class TestTelemetryServiceLocator(
    LoadRegisteredResource load
) : IResourceGroupLocator<TestTelemetryService>
{
    public async Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => await load(
        new(scope.TenantId, ResourceTypeId.Create(TestTelemetryService.Bindable), resourceId),
        cancellationToken) is { } resource && scope.Includes(resource.ResourceGroupId)
        ? resource.ResourceGroupId
        : null;
}

internal sealed record OtherTestTelemetryService(
    string Id,
    string TenantId
) : ITenantOwned;

internal sealed class OtherTestTelemetryServiceLocator(
    LoadRegisteredResource load
) : IResourceGroupLocator<OtherTestTelemetryService>
{
    public async Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => await load(
        new(scope.TenantId, ResourceTypeId.Create(TestTelemetryService.Unbindable), resourceId),
        cancellationToken) is { } resource && scope.Includes(resource.ResourceGroupId)
        ? resource.ResourceGroupId
        : null;
}
