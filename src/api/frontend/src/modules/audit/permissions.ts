// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { groupPermission, tenantPermission } from '../../shell/permissions'

// Mirrors the backend AuditPermissions IDs; see shell/permissions.ts.
export const auditPermissions = {
  tenantRead: tenantPermission('pole/audit.tenant.read'),
  resourceRead: groupPermission('pole/audit.resource.read'),
  administratorRecordsRead: tenantPermission('pole/audit.administrator-records.read'),
}
