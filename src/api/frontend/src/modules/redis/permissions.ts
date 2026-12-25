// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend RedisServicesPermissions IDs; see shell/permissions.ts.
export const redisPermissions = {
  read: groupPermission('pole/redis.read'),
  write: groupPermission('pole/redis.write'),
  delete: groupPermission('pole/redis.delete'),
}
