// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Search.Contracts;
using Pole.Workloads;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     A third-party searchable type, registered the way an external provider would: its own source type and its
///     own resource-group-scoped read permission, without any change to Search. Its read starts at Member, unlike the
///     built-in Viewer reads, so tests can tell the per-type read scopes apart.
/// </summary>
public static class TestWidgetSearchSource
{
    public const string Namespace = "third-party/widgets";
    public const string Read = Namespace + ".read";

    public static ResourceTypeId ResourceType { get; } = ResourceTypeId.Create("third-party/widget");

    public static SearchSourceType SourceType { get; } = new(ResourceType, "Widget", 3, Read);

    public static TenantPermissionSet Permissions { get; } = new(
        Namespace,
        [new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Member)]);

    public static IServiceCollection AddTestWidgetSearchSource(this IServiceCollection services) =>
        services.AddSingleton(SourceType).AddTenantPermissions(Permissions);
}
