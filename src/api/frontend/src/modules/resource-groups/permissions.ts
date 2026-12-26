// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission, tenantPermission } from '../../shell/permissions'

// Mirrors the backend ResourceGroupsPermissions IDs; see shell/permissions.ts.
export const resourceGroupPermissions = {
  read: groupPermission('pole/resource-groups.read'),
  write: groupPermission('pole/resource-groups.write'),
  deleteIsolationScope: groupPermission('pole/resource-groups.isolation-scopes.delete'),
  /** Tenant-wide: deleting a group ends the roles assigned in it. */
  delete: tenantPermission('pole/resource-groups.delete'),
}
