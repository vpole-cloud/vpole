// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { PaginatedResponse, Tenant } from '../../src/types'
import type { FakePoleApi, RecordedRequest } from './fakePoleApi'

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

/** The tenants the signed-in user belongs to. */
export const memberOf = (api: FakePoleApi, ...tenants: Tenant[]) =>
  api.json('GET', '/api/v1/tenants', tenants)

/** The resource tree beside every workspace, answered with no resource groups. */
export const noResourceGroups = (api: FakePoleApi) =>
  api.on('GET', '/api/v1/resource-groups', (request) => ({ body: page(request) }))

/** The overview's inventory requests, answered with empty pages. */
export const emptyOverview = (api: FakePoleApi) => {
  noResourceGroups(api)
  api.on('GET', '/api/v1/web-services', (request) => ({ body: page(request) }))
  api.on('GET', '/api/v1/resource-deployments/operations', (request) => ({
    body: {
      ...page(request),
      counts: { waiting: 0, accepted: 0, running: 0, applied: 0, failed: 0 },
      checkedAtUtc: '2026-11-01T09:00:00Z',
    },
  }))
}
