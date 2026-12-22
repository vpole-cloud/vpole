// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { accessAllows, type Permission, type PermissionContext } from '../shell/permissions'
import type { TenantAccess, TenantRole } from '../types'

/**
 * The backend permission catalog, for tests that need the access a built-in role receives. The
 * backend `ConsolePermissionCatalogTests` reads these literal entries and requires them to equal
 * `TenantPermissionCatalog` exactly, so a role here grants what the API grants.
 */
export const permissionCatalog: readonly {
  id: string
  scope: Permission['scope']
  defaultRole: TenantRole
}[] = [
  { id: 'pole/audit.administrator-records.read', scope: 'Tenant', defaultRole: 'Admin' },
  { id: 'pole/audit.resource.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/audit.tenant.read', scope: 'Tenant', defaultRole: 'Admin' },
  { id: 'pole/backups.archives.forget', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/backups.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/backups.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/backups.restore', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/backups.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/compute-profiles.read', scope: 'AnyMember', defaultRole: 'Viewer' },
  { id: 'pole/deployment-targets.read', scope: 'AnyMember', defaultRole: 'Viewer' },
  { id: 'pole/domains.delete', scope: 'Tenant', defaultRole: 'Member' },
  { id: 'pole/domains.read', scope: 'Tenant', defaultRole: 'Viewer' },
  { id: 'pole/domains.write', scope: 'Tenant', defaultRole: 'Member' },
  { id: 'pole/functions.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/functions.logs.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/functions.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/functions.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/git-providers.manage', scope: 'Tenant', defaultRole: 'Admin' },
  { id: 'pole/git-providers.read', scope: 'Tenant', defaultRole: 'Viewer' },
  { id: 'pole/gitops.manage', scope: 'Tenant', defaultRole: 'Admin' },
  { id: 'pole/gitops.read', scope: 'Tenant', defaultRole: 'Viewer' },
  { id: 'pole/postgres.credentials.read', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/postgres.credentials.rotate', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/postgres.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/postgres.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/postgres.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/private-access.grants.manage', scope: 'Tenant', defaultRole: 'Admin' },
  { id: 'pole/private-access.grants.read', scope: 'AnyMember', defaultRole: 'Viewer' },
  { id: 'pole/private-access.sessions.create', scope: 'AnyMember', defaultRole: 'Viewer' },
  { id: 'pole/quotas.read', scope: 'Tenant', defaultRole: 'Viewer' },
  { id: 'pole/redis.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/redis.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/redis.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/resource-connections.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/resource-connections.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/resource-connections.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/resource-deployments.logs.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/resource-deployments.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/resource-deployments.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/resource-groups.delete', scope: 'Tenant', defaultRole: 'Admin' },
  {
    id: 'pole/resource-groups.isolation-scopes.delete',
    scope: 'ResourceGroup',
    defaultRole: 'Member',
  },
  { id: 'pole/resource-groups.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/resource-groups.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/search.read', scope: 'AnyMember', defaultRole: 'Viewer' },
  { id: 'pole/seaweedfs.credentials.read', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/seaweedfs.credentials.rotate', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/seaweedfs.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/seaweedfs.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/seaweedfs.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/secrets.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/secrets.managed-bindings.write', scope: 'ResourceGroup', defaultRole: 'Admin' },
  { id: 'pole/secrets.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/secrets.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/source-builds.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/source-builds.logs.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/source-builds.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/source-builds.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/storage-profiles.read', scope: 'AnyMember', defaultRole: 'Viewer' },
  { id: 'pole/telemetry.bindings.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/telemetry.bindings.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/telemetry.destinations.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/telemetry.destinations.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/telemetry.destinations.use', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/telemetry.destinations.write', scope: 'ResourceGroup', defaultRole: 'Member' },
  { id: 'pole/tenants.members.manage', scope: 'Tenant', defaultRole: 'Admin' },
  { id: 'pole/tenants.members.read', scope: 'Tenant', defaultRole: 'Viewer' },
  { id: 'pole/tenants.owners.manage', scope: 'Tenant', defaultRole: 'Owner' },
  { id: 'pole/web-services.delete', scope: 'ResourceGroup', defaultRole: 'Member' },
  {
    id: 'pole/web-services.deployment-tokens.manage',
    scope: 'ResourceGroup',
    defaultRole: 'Admin',
  },
  { id: 'pole/web-services.read', scope: 'ResourceGroup', defaultRole: 'Viewer' },
  { id: 'pole/web-services.write', scope: 'ResourceGroup', defaultRole: 'Member' },
]

const rank: Record<TenantRole, number> = { Viewer: 0, Member: 1, Admin: 2, Owner: 3 }

/** The effective access the API returns for a tenant-wide role without roles in single groups. */
export function accessFor(tenantId: string, role: TenantRole | null): TenantAccess {
  const granted = permissionCatalog.filter(
    (item) => item.scope === 'AnyMember' || (role !== null && rank[role] >= rank[item.defaultRole]),
  )
  const ids = (grouped: boolean) =>
    granted
      .filter((item) => (item.scope === 'ResourceGroup') === grouped)
      .map((item) => item.id)
      .sort()
  return {
    tenantId,
    role,
    tenant: ids(false),
    resourceGroups: { all: ids(true), groups: {} },
  }
}

/** The effective access of a member with roles only in named groups. */
export function groupAccessFor(
  tenantId: string,
  roles: Readonly<Record<string, TenantRole>>,
): TenantAccess {
  return {
    tenantId,
    role: null,
    tenant: accessFor(tenantId, null).tenant,
    resourceGroups: {
      all: [],
      groups: Object.fromEntries(
        Object.entries(roles).map(([id, role]) => [
          id,
          accessFor(tenantId, role).resourceGroups.all,
        ]),
      ),
    },
  }
}

/** A `tenant.can` for test app services that grants what a built-in role receives. */
export const canFor =
  (role: TenantRole | null) => (permission: Permission, context?: PermissionContext) =>
    role !== null && accessAllows(accessFor('tenant', role), permission, context)
