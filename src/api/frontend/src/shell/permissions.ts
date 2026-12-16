// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantAccess } from '../types'

/** Where the API grants a permission; it mirrors the backend `TenantPermissionScope`. */
export type PermissionScope = 'Tenant' | 'ResourceGroup'

declare const declared: unique symbol

/**
 * A backend permission the console checks before offering an action. The API still decides. Only
 * `tenantPermission` and `groupPermission` produce one, so every check traces to a declaration the
 * backend catalog test reads.
 */
export interface Permission {
  readonly id: string
  readonly scope: PermissionScope
  readonly [declared]: true
}

/** Optional resource scope for a check. A resource group adds the permissions granted in it. */
export interface PermissionContext {
  resourceGroupId?: string
}

// Declare permissions only in a module's `permissions.ts`, with one string literal per call:
// a backend test reads those calls and requires each ID to exist in the catalog with this scope.
export const tenantPermission = (id: string) => ({ id, scope: 'Tenant' }) as Permission
export const groupPermission = (id: string) => ({ id, scope: 'ResourceGroup' }) as Permission

/**
 * Whether effective access grants a permission. A Tenant permission must be tenant-wide; a
 * ResourceGroup permission is granted in every group (`all`) or in the named group. Missing access
 * grants nothing.
 */
export function accessAllows(
  access: TenantAccess | null | undefined,
  permission: Permission,
  context: PermissionContext = {},
) {
  if (!access) return false
  if (permission.scope === 'Tenant') return access.tenant.includes(permission.id)
  return (
    access.resourceGroups.all.includes(permission.id) ||
    (context.resourceGroupId !== undefined &&
      Object.hasOwn(access.resourceGroups.groups, context.resourceGroupId) &&
      access.resourceGroups.groups[context.resourceGroupId].includes(permission.id))
  )
}
