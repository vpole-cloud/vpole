// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirror the backend WebServicesPermissions, SourceBuildsPermissions and
// ResourceConnectionsPermissions IDs; see shell/permissions.ts.
export const webServicePermissions = {
  read: groupPermission('pole/web-services.read'),
  write: groupPermission('pole/web-services.write'),
  delete: groupPermission('pole/web-services.delete'),
}
export const sourceBuildPermissions = {
  read: groupPermission('pole/source-builds.read'),
  write: groupPermission('pole/source-builds.write'),
  delete: groupPermission('pole/source-builds.delete'),
}
export const resourceConnectionPermissions = {
  read: groupPermission('pole/resource-connections.read'),
  write: groupPermission('pole/resource-connections.write'),
  delete: groupPermission('pole/resource-connections.delete'),
}
