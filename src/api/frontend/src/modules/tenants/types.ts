// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantRole } from '../../api/types'

export interface TenantMember {
  id: string
  tenantId: string
  userId: string
  email: string
  /** The tenant-wide role, or null for a member of `resourceGroupRoles` only. */
  role: TenantRole | null
  resourceGroupRoles: { resourceGroupId: string; role: TenantRole }[]
  isDefault: boolean
}
export interface TenantInvitation {
  revision: number
  id: string
  tenantId: string
  email: string
  role: TenantRole
  expiresAtUtc: string
  status: 'Pending' | 'Revoked' | 'Accepted'
  deliveryStatus: 'Pending' | 'Sent' | 'Failed'
}
export interface InvitationPreview {
  tenantName: string
  email: string
  role: TenantRole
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
