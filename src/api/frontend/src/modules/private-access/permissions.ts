// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { tenantPermission } from '../../shell/permissions'

// Mirrors the backend PrivateAccessPermissions IDs; see shell/permissions.ts.
export const privateAccessPermissions = {
  grantsManage: tenantPermission('pole/private-access.grants.manage'),
}
