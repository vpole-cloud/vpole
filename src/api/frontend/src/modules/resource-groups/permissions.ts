// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend ResourceGroupsPermissions IDs; see shell/permissions.ts.
export const resourceGroupPermissions = {
  write: groupPermission('pole/resource-groups.write'),
  delete: groupPermission('pole/resource-groups.delete'),
}
