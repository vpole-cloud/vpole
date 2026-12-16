// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { tenantPermission } from '../../shell/permissions'

// Mirrors the backend GitProvidersPermissions IDs; see shell/permissions.ts.
export const gitProviderPermissions = {
  read: tenantPermission('pole/git-providers.read'),
  manage: tenantPermission('pole/git-providers.manage'),
}
