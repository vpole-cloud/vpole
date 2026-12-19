// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { TenantAccess, TenantRole } from '../types'
import { jsonResponse } from './http'
import { accessFor } from './permissionCatalog'

const roles = new Map<string, TenantRole | null>()
const overrides = new Map<string, TenantAccess>()

/** Answers a tenant's access read with `access` instead of its role's, until cleared. */
export const overrideTenantAccess = (tenantId: string, access?: TenantAccess) =>
  access ? overrides.set(tenantId, access) : overrides.delete(tenantId)
/** Records the tenants and roles the API answers for. */
export const rememberTenants = (tenants: readonly { id: string; role: TenantRole | null }[]) => {
  roles.clear()
  for (const tenant of tenants) roles.set(tenant.id, tenant.role)
}

/**
 * Answers `GET /api/v1/tenants/{id}/access` for the tenants `TestAppShell` last rendered, as the
 * API would for their roles, and passes every other request to `fetch`. An unlisted tenant
 * receives the API's membership refusal.
 */
export function withTenantAccess(
  fetch: (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>,
) {
  return (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://localhost')
    const match = /\/api\/v1\/tenants\/([^/]+)\/access$/.exec(url.pathname)
    if (!match || (init?.method ?? 'GET') !== 'GET') return fetch(input, init)
    const tenantId = decodeURIComponent(match[1])
    const role = roles.get(tenantId)
    const override = overrides.get(tenantId)
    if (role !== undefined && override) return jsonResponse(override)
    return role !== undefined
      ? jsonResponse(accessFor(tenantId, role))
      : jsonResponse(
          { status: 403, code: 'tenant.authorization.membership-required', tenantId },
          403,
        )
  }
}

/** Whether the access route answers a request; see `withTenantAccess`. */
export const isAccessRequest = (input: RequestInfo | URL) =>
  /\/api\/v1\/tenants\/[^/]+\/access$/.test(new URL(String(input), 'http://localhost').pathname)
