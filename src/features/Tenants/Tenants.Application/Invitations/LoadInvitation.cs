// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Application.Mongo;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Invitations;

public sealed record InvitationPreviewDto(
    string TenantName,
    string Email,
    TenantRole? Role,
    IReadOnlyList<InvitationPreviewGroupRoleDto> ResourceGroupRoles,
    DateTime ExpiresAtUtc
);

public sealed record InvitationPreviewGroupRoleDto(
    string ResourceGroupName,
    TenantRole Role
);

public sealed class MongoLoadInvitation(
    IMongoCollection<Tenant> tenants,
    IMongoCollection<TenantInvitation> invitations,
    LoadResourceGroupNames loadResourceGroupNames,
    TimeProvider timeProvider
)
{
    public async Task<TenantInvitation?> ValidAsync(string token, CancellationToken ct) =>
        (await LoadAsync(token, ct))?.Invitation;

    public async Task<InvitationPreviewDto?> PreviewAsync(string token, CancellationToken ct) =>
        await LoadAsync(token, ct) is { } valid
            ? new InvitationPreviewDto(
                valid.Tenant.Name,
                valid.Invitation.Email,
                valid.Invitation.Role,
                valid.Invitation
                    .ResourceGroupRoles
                    .Select(role => new InvitationPreviewGroupRoleDto(
                        valid.ResourceGroupNames[role.ResourceGroupId],
                        role.Role))
                    .ToArray(),
                valid.Invitation.ExpiresAtUtc)
            : null;

    private async Task<ValidInvitation?> LoadAsync(string token, CancellationToken ct)
    {
        var invitation = await invitations.Find(InvitationFilters.ByTokenHash(InvitationIdentity.Hash(token)))
            .SingleOrDefaultAsync(ct);
        if (invitation is null || invitation.Status != TenantInvitationStatus.Pending ||
            invitation.ExpiresAtUtc <= timeProvider.GetUtcNow().UtcDateTime)
            return null;
        var tenant = await tenants.Find(TenantFilters.ById(invitation.TenantId)).SingleOrDefaultAsync(ct);
        if (tenant is null || !InvitationIdentity.IssuerCanGrant(tenant, invitation))
            return null;
        var groupIds = invitation.Assignment().GroupIds();
        var names = await loadResourceGroupNames(tenant.Id, groupIds, ct);
        return names.Count == groupIds.Length ? new ValidInvitation(invitation, tenant, names) : null;
    }

    public async Task<GetTenantInvitationsOutcome> ListAsync(
        string tenantId,
        InvitationActor actor,
        CancellationToken ct)
    {
        var tenant = await tenants.Find(TenantFilters.ById(tenantId)).SingleOrDefaultAsync(ct);
        if (tenant is null)
            return new TenantNotFound(tenantId);
        if (!InvitationIdentity.CanGrant(tenant, actor, TenantRole.Viewer))
            return new InvitationForbidden();
        return (await invitations.Find(InvitationFilters.ByTenant(tenant.Id)).ToListAsync(ct))
            .OrderByDescending(item => item.CreatedAtUtc)
            .Select(InvitationDto.From)
            .ToArray();
    }

    private sealed record ValidInvitation(
        TenantInvitation Invitation,
        Tenant Tenant,
        IReadOnlyDictionary<string, string> ResourceGroupNames
    );
}
