// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend ResourceDeploymentsPermissions IDs; see shell/permissions.ts.
export const resourceDeploymentPermissions = {
  read: groupPermission('pole/resource-deployments.read'),
  write: groupPermission('pole/resource-deployments.write'),
  readLogs: groupPermission('pole/resource-deployments.logs.read'),
}
export const resourceConnectionPermissions = {
  read: groupPermission('pole/resource-connections.read'),
  write: groupPermission('pole/resource-connections.write'),
  delete: groupPermission('pole/resource-connections.delete'),
}
