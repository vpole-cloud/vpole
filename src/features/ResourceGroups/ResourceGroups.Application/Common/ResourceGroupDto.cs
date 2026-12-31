// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceGroups.Application.Common;

public sealed record ResourceGroupDto(
    string Id,
    string Name,
    string Description,
    string DefaultIsolationScopeId,
    string Lifecycle,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    long ResourceCount,
    IEnumerable<string> Tags,
    GitResourceStatus? GitOps = null
);

/// <param name="Kind">
///     The kind that names this resource in a manifest and in a request, or null for a type that has none.
/// </param>
/// <param name="Deployment">
///     How far the configuration of this resource reached its cluster. Null when it has no deployment or several,
///     and when the caller may not read deployments in this group.
/// </param>
/// <param name="KeptUntilUtc">
///     Set for a deleted resource: until when its data is kept. After this time vPole is erasing the data.
/// </param>
public sealed record ResourceRegistrationDto(
    string RegistrationId,
    string ResourceId,
    string ResourceTypeId,
    string? Kind,
    string DisplayName,
    string? OwningPluginId,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    ResourceDeploymentStateDto? Deployment,
    DateTime? KeptUntilUtc
);
