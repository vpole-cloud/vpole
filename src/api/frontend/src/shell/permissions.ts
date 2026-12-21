// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantAccess } from '../types'

/** Where the API grants a permission; it mirrors the backend `TenantPermissionScope`. */
export type PermissionScope = 'Tenant' | 'ResourceGroup' | 'AnyMember'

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
  /** Grants the permission when at least one group does; see `inAnyGroup`. */
  anyGroup?: boolean
}

/**
 * For the entry point of an action whose form then chooses the group, such as "New service". The
 * form offers only the groups that grant the permission, and the action checks the chosen one.
 */
export const inAnyGroup: PermissionContext = { anyGroup: true }

// Declare permissions only in a module's `permissions.ts`, with one string literal per call:
// a backend test reads those calls and requires each ID to exist in the catalog with this scope.
export const tenantPermission = (id: string) => ({ id, scope: 'Tenant' }) as Permission
export const groupPermission = (id: string) => ({ id, scope: 'ResourceGroup' }) as Permission

/**
 * Whether effective access grants a permission. A Tenant or AnyMember permission is listed in
 * `tenant`; a
 * ResourceGroup permission is granted in every group (`all`), in the named group, or in some group
 * when the context asks for any. Missing access grants nothing.
 */
export function accessAllows(
  access: TenantAccess | null | undefined,
  permission: Permission,
  context: PermissionContext = {},
) {
  if (!access) return false
  if (permission.scope !== 'ResourceGroup') return access.tenant.includes(permission.id)
  return (
    access.resourceGroups.all.includes(permission.id) ||
    (context.resourceGroupId !== undefined &&
      Object.hasOwn(access.resourceGroups.groups, context.resourceGroupId) &&
      access.resourceGroups.groups[context.resourceGroupId].includes(permission.id)) ||
    (context.anyGroup === true &&
      Object.values(access.resourceGroups.groups).some((ids) => ids.includes(permission.id)))
  )
}

/**
 * Whether the API has answered that the reader lacks a permission. While the answer is unknown
 * (loading, or the access read failed) nothing is denied: the view loads and the API decides.
 */
export function accessDenied(
  tenant: {
    can: (permission: Permission, context?: PermissionContext) => boolean
    accessUnknown?: boolean
  },
  permission: Permission,
) {
  return !tenant.accessUnknown && !tenant.can(permission)
}
