// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PaginatedResponse, Tenant, TenantRole } from '../../src/types'
import { openCluster } from '../../src/test/cluster'
import { accessFor, groupAccessFor } from '../../src/test/permissionCatalog'
import type { FakePoleApi, RecordedRequest } from './fakePoleApi'
import { serviceTelemetry } from './telemetry'

export const alpha: Tenant = { id: 'tenant-a', name: 'Alpha', role: 'Owner', isDefault: true }
export const beta: Tenant = { id: 'tenant-b', name: 'Beta', role: 'Viewer', isDefault: false }

export const ada = { subject: 'user-ada', username: 'ada' }

/** A page of results shaped like the API's paginated responses, echoing the requested paging. */
export const page = <T>(request: RecordedRequest, items: T[] = []): PaginatedResponse<T> => ({
  items,
  totalCount: items.length,
  pageNumber: Number(request.query.get('pageNumber') ?? 1),
  pageSize: Number(request.query.get('pageSize') ?? 10),
})

/** A page of results shaped like the GitOps API's pages, which report whether more follow. */
export const gitOpsPage = <T>(request: RecordedRequest, items: T[] = [], hasMore = false) => ({
  items,
  page: Number(request.query.get('page') ?? 1),
  pageSize: Number(request.query.get('pageSize') ?? 50),
  hasMore,
})

/** Nobody has chosen where telemetry goes. */
const noTelemetry = (api: FakePoleApi) => {
  api.on('GET', '/api/v1/telemetry/bindings', ({ query }) => ({
    body: serviceTelemetry(query.get('resourceType')!, query.get('resourceId')!),
  }))
  api.problem('GET', /^\/api\/v1\/telemetry\/group-defaults\/[^/]+$/, 404, {
    detail: 'The resource group has no default.',
    code: 'telemetry.group-default-not-found',
  })
}

/**
 * The tenants the signed-in user belongs to, and the effective permissions the API answers for
 * each tenant's role. Another tenant is refused as the API refuses a non-member.
 */
export const memberOf = (api: FakePoleApi, ...tenants: Tenant[]) => {
  api.on('GET', /^\/api\/v1\/tenants\/[^/]+\/access$/, (request) => {
    const tenantId = decodeURIComponent(request.path.split('/')[4])
    const tenant = tenants.find((item) => item.id === tenantId)
    return tenant
      ? { body: accessFor(tenant.id, tenant.role) }
      : {
          status: 403,
          headers: { 'Content-Type': 'application/problem+json' },
          body: { status: 403, title: 'Tenant membership required.' },
        }
  })
  // Every tenant member may read it, and every creation form does.
  api.json('GET', '/api/v1/cluster', openCluster)
  // The pages of all services and groups do.
  noTelemetry(api)
  return api.json('GET', '/api/v1/tenants', tenants)
}

/** A member of one tenant whose permissions come only from a role in each named resource group. */
export const groupMemberOf = (
  api: FakePoleApi,
  tenant: Tenant,
  roles: Readonly<Record<string, TenantRole>>,
) => {
  memberOf(api, { ...tenant, role: null })
  api.json('GET', `/api/v1/tenants/${tenant.id}/access`, groupAccessFor(tenant.id, roles))
}

/** The inventory of resource groups, answered with an empty page. */
export const noResourceGroups = (api: FakePoleApi) =>
  api.on('GET', '/api/v1/resource-groups', (request) => ({ body: page(request) }))

/** The overview's inventory requests, answered with empty pages. */
export const emptyOverview = (api: FakePoleApi) => {
  noResourceGroups(api)
  api.on('GET', '/api/v1/web-services', (request) => ({ body: page(request) }))
  api.on('GET', '/api/v1/resource-deployments/operations', (request) => ({
    body: {
      ...page(request),
      counts: { waiting: 0, accepted: 0, running: 0, applied: 0, retrying: 0, failed: 0 },
      checkedAtUtc: '2026-11-01T09:00:00Z',
    },
  }))
}
