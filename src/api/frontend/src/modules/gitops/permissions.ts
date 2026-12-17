// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { tenantPermission } from '../../shell/permissions'

// Mirrors the backend GitOpsPermissions IDs; see shell/permissions.ts.
export const gitOpsPermissions = {
  read: tenantPermission('pole/gitops.read'),
  manage: tenantPermission('pole/gitops.manage'),
}
