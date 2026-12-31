// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import type { LostConnections, ResourceDeletionConnections } from '../../data/resourceDeletion'
import type { PaginatedResponse, ResourcePlacement } from '../../types'
import type { RedisService, RedisInput, RedisUpdateInput } from './types'

export async function fetchRedisServices(
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  pageNumber = 1,
  pageSize = 8,
  search = '',
) {
  const query = new URLSearchParams({ pageNumber: String(pageNumber), pageSize: String(pageSize) })
  if (search.trim()) query.set('search', search.trim())
  return fetchJson<PaginatedResponse<RedisService>>(
    `${apiBaseUrl}/api/v1/redis-services/?${query}`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}

export async function fetchRedisService(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<RedisService>(`${apiBaseUrl}/api/v1/redis-services/${encodeURIComponent(id)}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

export async function createRedisService(
  apiBaseUrl: string,
  input: RedisInput,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<{ redisId: string; placement: ResourcePlacement }>(
    `${apiBaseUrl}/api/v1/redis-services/`,
    {
      method: 'POST',
      headers: buildHeaders(token, tenantId),
      body: JSON.stringify(input),
      signal,
    },
  )
}

type ReadRedisService = Pick<RedisService, 'id' | 'name' | 'revision'>

/**
 * Lets a command change the service with this name only while it is still the given one, at the given revision;
 * otherwise the server answers 412. The value is the `ETag` that a read returns.
 */
const ifUnchanged = ({ id, revision }: ReadRedisService) => ({ 'If-Match': `"${id}.${revision}"` })

export async function updateRedisService(
  apiBaseUrl: string,
  service: ReadRedisService,
  input: RedisUpdateInput,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<Pick<RedisService, 'id' | 'placement'>>(
    `${apiBaseUrl}/api/v1/redis-services/${encodeURIComponent(service.name)}`,
    {
      method: 'PUT',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(service) },
      body: JSON.stringify(input),
      signal,
    },
  )
}

/** What the user must confirm before the service is deleted. */
export async function fetchRedisServiceDeletion(
  apiBaseUrl: string,
  name: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<ResourceDeletionConnections>(
    `${apiBaseUrl}/api/v1/redis-services/${encodeURIComponent(name)}/deletion`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}

/** The server answers 409 when `confirmedConnections` no longer covers exactly the service's connections. */
export async function deleteRedisService(
  apiBaseUrl: string,
  service: ReadRedisService,
  confirmedConnections: string | null,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = confirmedConnections ? `?${new URLSearchParams({ confirmedConnections })}` : ''
  return sendWithoutResponse(
    `${apiBaseUrl}/api/v1/redis-services/${encodeURIComponent(service.name)}${query}`,
    {
      method: 'DELETE',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(service) },
      signal,
    },
  )
}

const retentionPath = (apiBaseUrl: string, service: ReadRedisService, operation: string) =>
  `${apiBaseUrl}/api/v1/redis-services/${encodeURIComponent(service.name)}/${operation}`

/**
 * Starts a deleted service again, with its data and connections. The server answers 412 when the service has another
 * version by then.
 */
export function restoreRedisService(
  apiBaseUrl: string,
  service: ReadRedisService,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<{ lostConnections: LostConnections }>(
    retentionPath(apiBaseUrl, service, 'restore'),
    {
      method: 'POST',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(service) },
      signal,
    },
  )
}

/** Ends the time to restore, so the data is erased now. */
export function eraseRedisService(
  apiBaseUrl: string,
  service: ReadRedisService,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendWithoutResponse(retentionPath(apiBaseUrl, service, 'erase'), {
    method: 'POST',
    headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(service) },
    signal,
  })
}
