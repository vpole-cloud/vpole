// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Tenant, TenantAccess, TenantRole } from '../types'
import { buildHeaders, fetchJson } from './transport'

type TenantResponse = Omit<Tenant, 'role'> & {
  role: unknown
}

const tenantRoles = new Set<TenantRole>(['Viewer', 'Member', 'Admin', 'Owner'])

/** Null is a member of selected resource groups only; any other unknown value is an error. */
export function normalizeTenantRole(role: unknown): TenantRole | null {
  if (role === null) return null
  if (typeof role === 'string' && tenantRoles.has(role as TenantRole)) return role as TenantRole

  throw new Error(`Unknown tenant role value: ${String(role)}`)
}

export async function fetchTenants(apiBaseUrl: string, token?: string, signal?: AbortSignal) {
  const tenants = await fetchJson<TenantResponse[]>(`${apiBaseUrl}/api/v1/tenants`, {
    headers: buildHeaders(token),
    signal,
  })

  return tenants.map((tenant) => ({
    ...tenant,
    role: normalizeTenantRole(tenant.role),
  }))
}

type TenantAccessResponse = Omit<TenantAccess, 'role'> & { role: unknown }

const permissionIds = (value: unknown, field: string) => {
  if (!Array.isArray(value) || value.some((item) => typeof item !== 'string'))
    throw new Error(`Tenant access has an invalid ${field} list.`)
  return [...(value as string[])]
}

/**
 * The caller's effective permissions in the route tenant. Tenant discovery needs no tenant header;
 * the route names the tenant and the API answers only from the caller's live membership.
 */
export async function fetchTenantAccess(
  apiBaseUrl: string,
  tenantId: string,
  token?: string,
  signal?: AbortSignal,
): Promise<TenantAccess> {
  const access = await fetchJson<TenantAccessResponse>(
    `${apiBaseUrl}/api/v1/tenants/${encodeURIComponent(tenantId)}/access`,
    { headers: buildHeaders(token), signal },
  )
  const groups = access.resourceGroups?.groups
  if (typeof groups !== 'object' || groups === null || Array.isArray(groups))
    throw new Error('Tenant access has an invalid resource group map.')
  return {
    tenantId: access.tenantId,
    role: normalizeTenantRole(access.role),
    tenant: permissionIds(access.tenant, 'tenant'),
    resourceGroups: {
      all: permissionIds(access.resourceGroups.all, 'resource group'),
      groups: Object.fromEntries(
        Object.entries(groups).map(([id, ids]) => [id, permissionIds(ids, 'resource group')]),
      ),
    },
  }
}
