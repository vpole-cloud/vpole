// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Realtime.Application;
using Pole.Features.Realtime.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Realtime;

/// <summary>
///     Every realtime topic of the production composition is classified on purpose, and every resource-group topic
///     is authorized by a resource-group permission and, when it is subscribed per resource, a registered locator.
/// </summary>
public sealed class RealtimeTopicArchitectureTests
{
    /// <summary>
    ///     The reviewed classification. A new topic fails until it is added here, so a group-owned topic cannot
    ///     silently fall back to tenant-wide delivery. Tenant topics carry tenant-wide data or eligibility.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, RealtimeScope> Classification =
        new Dictionary<string, RealtimeScope>(StringComparer.Ordinal)
        {
            ["compute-eligibility"] = RealtimeScope.Tenant,
            ["compute-profiles"] = RealtimeScope.Platform,
            ["deployment-target-eligibility"] = RealtimeScope.Tenant,
            ["deployment-targets"] = RealtimeScope.Platform,
            ["domains"] = RealtimeScope.Tenant,
            ["git"] = RealtimeScope.Tenant,
            ["operations"] = RealtimeScope.ResourceGroup,
            ["postgres"] = RealtimeScope.ResourceGroup,
            ["redis"] = RealtimeScope.ResourceGroup,
            ["resource-connections"] = RealtimeScope.ResourceGroup,
            ["resource-groups"] = RealtimeScope.ResourceGroup,
            ["runtime-observations"] = RealtimeScope.ResourceGroup,
            ["seaweedfs"] = RealtimeScope.ResourceGroup,
            ["search"] = RealtimeScope.Tenant,
            ["secrets"] = RealtimeScope.ResourceGroup,
            ["source-builds"] = RealtimeScope.ResourceGroup,
            ["storage-eligibility"] = RealtimeScope.Tenant,
            ["storage-observations"] = RealtimeScope.Platform,
            ["storage-profiles"] = RealtimeScope.Platform,
            ["tenant-access"] = RealtimeScope.User,
            ["tenant-members"] = RealtimeScope.Tenant,
            ["web-services"] = RealtimeScope.ResourceGroup,
            ["workspace-inventory"] = RealtimeScope.ResourceGroup,
        };

    /// <summary>Group topics whose resource IDs are list filters over several resource types, not one located resource.</summary>
    private static readonly string[] FilterTopics = ["operations", "resource-connections", "workspace-inventory"];

    /// <summary>
    ///     Tenant topics that also members of selected groups only may subscribe to. Their hints refresh reads that
    ///     every member has; another tenant topic names the Tenant-scoped permission of its reads.
    /// </summary>
    private static readonly string[] AnyMemberTopics =
        ["compute-eligibility", "deployment-target-eligibility", "search", "storage-eligibility"];

    private static IReadOnlyList<RealtimeTopic> Topics { get; } = ProductionFeatures.ProductionRegistrations
        .Where(descriptor => descriptor.ServiceType == typeof(RealtimeTopic))
        .Select(descriptor => descriptor.ImplementationInstance)
        .OfType<RealtimeTopic>()
        .ToArray();

    [Fact]
    public void Every_production_topic_is_classified()
    {
        Assert.Equal(
            Classification.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            Topics.Select(topic => KeyValuePair.Create(topic.Name, topic.Scope))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_topic_declares_its_read_permission_and_located_resource_type()
    {
        var registry = new RealtimeTopicRegistry(Topics, new RealtimeOptions());
        var errors = registry.Validate(
            new TenantPermissionCatalog(ProductionFeatures.PermissionSets),
            ProductionFeatures.Locators);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        Assert.Equal(
            FilterTopics,
            Topics.Where(topic => topic.Scope == RealtimeScope.ResourceGroup && !topic.LocatesResources)
                .Select(topic => topic.Name)
                .Order(StringComparer.Ordinal));
        Assert.Equal(
            AnyMemberTopics,
            Topics.Where(topic => topic is { Scope: RealtimeScope.Tenant, ReadPermission: null })
                .Select(topic => topic.Name)
                .Order(StringComparer.Ordinal));
    }
}
