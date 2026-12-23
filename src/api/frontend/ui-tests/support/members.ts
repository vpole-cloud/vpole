// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantRole } from '../../src/api/types'
import { alpha } from './world'

export const member = (
  id: string,
  email: string,
  role: TenantRole | null,
  resourceGroupRoles: { resourceGroupId: string; role: TenantRole }[] = [],
) => ({
  id,
  tenantId: alpha.id,
  userId: `user-${id}`,
  email,
  role,
  resourceGroupRoles,
  isDefault: true,
  revision: 1,
})

export const invitation = (id: string, email: string, changes = {}) => ({
  id,
  tenantId: alpha.id,
  email,
  role: 'Viewer' as TenantRole | null,
  resourceGroupRoles: [] as { resourceGroupId: string; role: TenantRole }[],
  revision: 1,
  expiresAtUtc: '2099-01-01T00:00:00Z',
  status: 'Pending',
  deliveryStatus: 'Sent',
  ...changes,
})
