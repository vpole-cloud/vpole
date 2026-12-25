// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend PostgresPermissions IDs; see shell/permissions.ts.
export const postgresPermissions = {
  read: groupPermission('pole/postgres.read'),
  write: groupPermission('pole/postgres.write'),
  delete: groupPermission('pole/postgres.delete'),
  credentialsRead: groupPermission('pole/postgres.credentials.read'),
  credentialsRotate: groupPermission('pole/postgres.credentials.rotate'),
}
