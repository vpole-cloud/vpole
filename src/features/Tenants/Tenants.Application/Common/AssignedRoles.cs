// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Common;

/// <summary>The roles in a request body; both are required, so leaving one out never clears it by accident.</summary>
public interface IAssignedRoles
{
    TenantRole? Role { get; }
    IReadOnlyList<TenantMemberGroupRoleDto> ResourceGroupRoles { get; }
}

public static class AssignedRolesExtensions
{
    /// <summary>The domain value of a validated body.</summary>
    public static TenantRoleAssignment ToAssignment(this IAssignedRoles roles) => TenantRoleAssignment.Create(
        roles.Role,
        roles.ResourceGroupRoles.Select(item => new TenantMemberGroupRole(item.ResourceGroupId, item.Role)));

    /// <summary>Accepts exactly the assignments that <see cref="TenantRoleAssignment.Create" /> accepts.</summary>
    public static IRuleBuilderOptionsConditions<T, TBody> AssignedRoles<T, TBody>(this IRuleBuilder<T, TBody> rule)
        where TBody : IAssignedRoles => rule.Custom((roles, context) =>
    {
        if (roles.Role is { } role && !Enum.IsDefined(role))
            context.AddFailure("Role", "The role is unknown.");
        if (roles.ResourceGroupRoles is not { } groups)
        {
            context.AddFailure("ResourceGroupRoles", "The resource group roles are required.");
            return;
        }

        if (roles.Role is null && groups.Count == 0)
            context.AddFailure("Role", "Assign a tenant-wide role or a role in at least one resource group.");
        if (groups.Count > TenantRoleAssignment.MaximumResourceGroupRoles)
            context.AddFailure(
                "ResourceGroupRoles",
                $"Assign roles in at most {TenantRoleAssignment.MaximumResourceGroupRoles} resource groups.");
        if (groups.Any(item => item is null || !ObjectId.TryParse(item.ResourceGroupId, out _)))
            context.AddFailure("ResourceGroupRoles", "A resource group ID is invalid.");
        else if (groups.DistinctBy(item => item.ResourceGroupId, StringComparer.OrdinalIgnoreCase).Count() !=
                 groups.Count)
            context.AddFailure("ResourceGroupRoles", "Assign one role in each resource group.");
        if (groups.Any(item => item is not null && (!Enum.IsDefined(item.Role) || item.Role == TenantRole.Owner)))
            context.AddFailure("ResourceGroupRoles", "A role in a resource group is Viewer, Member or Admin.");
    });
}
