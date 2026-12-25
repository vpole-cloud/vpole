// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend BackupsPermissions IDs; see shell/permissions.ts.
export const backupPermissions = {
  read: groupPermission('pole/backups.read'),
  write: groupPermission('pole/backups.write'),
  delete: groupPermission('pole/backups.delete'),
  restore: groupPermission('pole/backups.restore'),
  archivesForget: groupPermission('pole/backups.archives.forget'),
}
