// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { tenantPermission } from '../../shell/permissions'

// Mirrors the backend DomainsPermissions IDs; see shell/permissions.ts.
export const domainPermissions = {
  read: tenantPermission('pole/domains.read'),
  write: tenantPermission('pole/domains.write'),
  delete: tenantPermission('pole/domains.delete'),
}
