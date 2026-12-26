// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Realtime.Contracts;

namespace Pole.Features.Realtime.Application;

public sealed class RealtimeTopicRegistry
{
    private readonly HashSet<string> _enabled;
    private readonly IReadOnlyDictionary<string, RealtimeTopic> _topics;

    public RealtimeTopicRegistry(IEnumerable<RealtimeTopic> topics, RealtimeOptions options)
    {
        var registered = topics.ToArray();
        if (registered.Any(topic => string.IsNullOrWhiteSpace(topic.Name) || topic.Name.Length > 100) || registered
                .GroupBy(topic => topic.Name, StringComparer.Ordinal)
                .Any(group => group.Count() != 1))
            throw new InvalidOperationException("Realtime topics require unique nonempty identities.");
        if (registered.FirstOrDefault(topic => !HasValidShape(topic)) is { } invalid)
            throw new InvalidOperationException(
                $"Realtime topic '{invalid.Name}' must be classified with a defined scope. A resource-group " +
                "topic names a read permission and at most one resource type, by type or by name; a tenant topic may " +
                "name a read permission; other topics name neither.");
        _topics = registered.ToDictionary(topic => topic.Name, StringComparer.Ordinal);
        _enabled = options.EnabledTopics.ToHashSet(StringComparer.Ordinal);
        if (options.Enabled && _enabled.Any(topic => !_topics.ContainsKey(topic)))
            throw new InvalidOperationException("Realtime:EnabledTopics contains an unregistered topic.");
    }

    public IReadOnlyCollection<RealtimeTopic> Topics => _topics.Values.ToArray();

    public RealtimeTopic? Find(string name) => _topics.GetValueOrDefault(name);
    public bool IsEnabled(string name) => _enabled.Count == 0 || _enabled.Contains(name);

    /// <summary>
    ///     Why the topics are invalid for the catalog and locators: a read permission is declared with the topic's
    ///     scope, and any resource type a topic names has a registered group locator.
    /// </summary>
    public IReadOnlyList<string> Validate(TenantPermissionCatalog catalog, ResourceGroupLocators locators) => _topics
        .Values
        .Where(topic => topic.ReadPermission is not null)
        .SelectMany(topic => Errors(topic, catalog, locators))
        .ToArray();

    private static IEnumerable<string> Errors(
        RealtimeTopic topic,
        TenantPermissionCatalog catalog,
        ResourceGroupLocators locators)
    {
        var expected = topic.Scope == RealtimeScope.ResourceGroup
            ? TenantPermissionScope.ResourceGroup
            : TenantPermissionScope.Tenant;
        if (catalog.ScopeOf(topic.ReadPermission!) != expected)
            yield return
                $"Realtime topic '{topic.Name}' reads with '{topic.ReadPermission}', which is not a declared " +
                $"{expected}-scoped permission.";
        if (topic.ResourceType is { } type && !locators.Contains(type))
            yield return
                $"Realtime topic '{topic.Name}' locates '{type.FullName}', which has no resource-group locator.";
        if (topic.ResourceTypeName is { } name && locators.FindNamed(name) is null)
            yield return $"Realtime topic '{topic.Name}' locates the unregistered resource type name '{name}'.";
    }

    private static bool HasValidShape(RealtimeTopic topic) => Enum.IsDefined(topic.Scope) &&
        (topic.Scope == RealtimeScope.ResourceGroup
            ? !string.IsNullOrWhiteSpace(topic.ReadPermission) &&
            !(topic.ResourceType is not null && topic.ResourceTypeName is not null) &&
            (topic.ResourceTypeName is null || !string.IsNullOrWhiteSpace(topic.ResourceTypeName))
            : topic is { ResourceType: null, ResourceTypeName: null } && (topic.ReadPermission is null ||
                (topic.Scope == RealtimeScope.Tenant && !string.IsNullOrWhiteSpace(topic.ReadPermission))));
}

/// <summary>
///     Prevents enabled realtime startup with a topic whose permission or resource type multitenancy cannot authorize.
/// </summary>
public sealed class RealtimeTopicStartupValidation(
    IServiceProvider services
) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var registry = services.GetRequiredService<RealtimeTopicRegistry>();
        if (registry.Topics.All(topic => topic.ReadPermission is null))
            return Task.CompletedTask;
        var errors = registry.Validate(
            services.GetRequiredService<TenantPermissionCatalog>(),
            services.GetRequiredService<ResourceGroupLocators>());
        if (errors.Count > 0)
            throw new InvalidOperationException(
                "The realtime topics are invalid:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
