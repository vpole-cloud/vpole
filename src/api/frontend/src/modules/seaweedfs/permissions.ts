// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend SeaweedFSPermissions IDs; see shell/permissions.ts.
export const seaweedFSPermissions = {
  read: groupPermission('pole/seaweedfs.read'),
  write: groupPermission('pole/seaweedfs.write'),
  delete: groupPermission('pole/seaweedfs.delete'),
  credentialsRead: groupPermission('pole/seaweedfs.credentials.read'),
  credentialsRotate: groupPermission('pole/seaweedfs.credentials.rotate'),
}
