// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantRole } from '../../api/types'

export interface ResourceGroupRole {
  resourceGroupId: string
  role: TenantRole
}
/** Every role of a member or an invitation; a write replaces all of them. */
export interface AssignedRoles {
  /** The tenant-wide role, or null for access to the groups of `resourceGroupRoles` only. */
  role: TenantRole | null
  resourceGroupRoles: ResourceGroupRole[]
}
export interface TenantMember extends AssignedRoles {
  id: string
  tenantId: string
  userId: string
  email: string
  isDefault: boolean
  /** Changes with the roles; a write names the revision it was based on. */
  revision: number
}
export interface TenantInvitation extends AssignedRoles {
  revision: number
  id: string
  tenantId: string
  email: string
  expiresAtUtc: string
  status: 'Pending' | 'Revoked' | 'Accepted'
  deliveryStatus: 'Pending' | 'Sent' | 'Failed'
}
export interface InvitationPreview {
  tenantName: string
  email: string
  role: TenantRole | null
  resourceGroupRoles: { resourceGroupName: string; role: TenantRole }[]
  expiresAtUtc: string
}
export interface InvitationAccepted {
  tenantId: string
  defaultTenantId: string
}
/** What a platform Owner recovery did; an invitation grants membership only once accepted. */
export interface TenantOwnerRecovery {
  tenantId: string
  email: string
  result: 'Promoted' | 'AlreadyOwner' | 'Invited'
  memberId: string | null
  invitationId: string | null
  invitationExpiresAtUtc: string | null
  /** An invitation still pending for the email was replaced; its earlier link no longer works. */
  replacedInvitation: boolean
}
