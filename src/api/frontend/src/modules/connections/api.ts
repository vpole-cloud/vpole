// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson } from '../../api/transport'
import type { PaginatedResponse } from '../../types'
import type { ResourceConnection } from './types'

export function fetchResourceConnections(
  base: string,
  { type, id }: { type: string; id: string },
  pageNumber: number,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = new URLSearchParams({
    sourceResourceType: type,
    sourceResourceId: id,
    pageNumber: String(pageNumber),
    pageSize: '100',
  })
  return fetchJson<PaginatedResponse<ResourceConnection>>(
    `${base}/api/v1/resource-connections/?${query}`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}

/** Every network connection that starts at one application. */
export async function fetchNetworksFrom(
  base: string,
  source: { type: string; id: string },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const items: ResourceConnection[] = []
  for (let page = 1; ; page++) {
    const next = await fetchResourceConnections(base, source, page, token, tenantId, signal)
    items.push(...next.items)
    if (items.length >= next.totalCount || !next.items.length) return items
  }
}

/** Names a resource as a manifest does. */
export interface ResourceReference {
  kind: string
  name: string
}

export function createResourceConnection(
  base: string,
  input: {
    name: string
    source: ResourceReference
    destination: ResourceReference
    endpoint: string
  },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<{ id: string; name: string; generation: number; status: string }>(
    `${base}/api/v1/resource-connections/`,
    { method: 'POST', headers: buildHeaders(token, tenantId), body: JSON.stringify(input), signal },
  )
}

/** Deletes the connection only while it is the one that was read: another version answers 412. */
export function deleteResourceConnection(
  base: string,
  { id, name, generation }: Pick<ResourceConnection, 'id' | 'name' | 'generation'>,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<{ id: string; generation: number; status: string }>(
    `${base}/api/v1/resource-connections/${encodeURIComponent(name)}`,
    {
      method: 'DELETE',
      headers: { ...buildHeaders(token, tenantId), 'If-Match': `"${id}.${generation}"` },
      signal,
    },
  )
}
