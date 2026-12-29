// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirror the backend WebServicesPermissions and SourceBuildsPermissions IDs; see shell/permissions.ts.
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
