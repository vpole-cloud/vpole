// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { tenantPermission } from '../../shell/permissions'

// Mirrors the backend TenantsPermissions IDs; see shell/permissions.ts.
export const tenantMemberPermissions = {
  membersRead: tenantPermission('pole/tenants.members.read'),
  membersManage: tenantPermission('pole/tenants.members.manage'),
  ownersManage: tenantPermission('pole/tenants.owners.manage'),
}
