// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission } from '../../shell/permissions'

// Mirrors the backend SecretsPermissions IDs; see shell/permissions.ts.
export const secretPermissions = {
  read: groupPermission('pole/secrets.read'),
  write: groupPermission('pole/secrets.write'),
  delete: groupPermission('pole/secrets.delete'),
  managedBindingsWrite: groupPermission('pole/secrets.managed-bindings.write'),
}
