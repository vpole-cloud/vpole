// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  buildHeaders,
  fetchJson,
  request,
  sendJson,
  sendWithoutResponse,
} from '../../api/transport'
import type { LostConnections, ResourceDeletionConnections } from '../../data/resourceDeletion'
import type { PaginatedResponse, ResourcePlacement } from '../../types'
import type { SeaweedFSBucket, SeaweedFSInput, SeaweedFSInstance, SeaweedFSMode } from './types'

export interface SeaweedFSApi {
  baseUrl: string
  token?: string
  tenantId?: string
}

export function listSeaweedFS(
  api: SeaweedFSApi,
  pageNumber: number,
  pageSize: number,
  search: string,
  signal: AbortSignal,
) {
  const query = new URLSearchParams({
    pageNumber: String(pageNumber),
    pageSize: String(pageSize),
    search,
  })
  return fetchJson<PaginatedResponse<SeaweedFSInstance>>(
    `${api.baseUrl}/api/v1/seaweedfs/?${query}`,
    {
      headers: buildHeaders(api.token, api.tenantId),
      signal,
    },
  )
}

export function getSeaweedFS(api: SeaweedFSApi, id: string, signal: AbortSignal) {
  return fetchJson<SeaweedFSInstance>(`${api.baseUrl}/api/v1/seaweedfs/${encodeURIComponent(id)}`, {
    headers: buildHeaders(api.token, api.tenantId),
    signal,
  })
}

export function createSeaweedFS(api: SeaweedFSApi, input: SeaweedFSInput, signal: AbortSignal) {
  return sendJson<{ seaweedFSId: string; placement: ResourcePlacement }>(
    `${api.baseUrl}/api/v1/seaweedfs/`,
    {
      method: 'POST',
      headers: buildHeaders(api.token, api.tenantId),
      body: JSON.stringify(input),
      signal,
    },
  )
}

/** Reads and buckets take the instance's ID, its change, deletion, restore and erasure its name. */
function instancePath(api: SeaweedFSApi, idOrName: string) {
  return `${api.baseUrl}/api/v1/seaweedfs/${encodeURIComponent(idOrName)}`
}

export function getSeaweedFSCapacity(
  api: SeaweedFSApi,
  mode: SeaweedFSMode,
  sizeGb: number,
  usesExistingPostgres: boolean,
  signal: AbortSignal,
) {
  const query = new URLSearchParams({
    mode,
    sizeGb: String(sizeGb),
    usesExistingPostgres: String(usesExistingPostgres),
  })
  return fetchJson<{ storageGb: number; workloadInstances: number }>(
    `${api.baseUrl}/api/v1/seaweedfs/capacity?${query}`,
    {
      headers: buildHeaders(api.token, api.tenantId),
      signal,
    },
  )
}

export function listSeaweedFSBuckets(api: SeaweedFSApi, id: string, signal: AbortSignal) {
  return fetchJson<SeaweedFSBucket[]>(`${instancePath(api, id)}/buckets`, {
    headers: buildHeaders(api.token, api.tenantId),
    signal,
  })
}

export function createSeaweedFSBucket(
  api: SeaweedFSApi,
  id: string,
  name: string,
  signal: AbortSignal,
) {
  return sendJson<SeaweedFSBucket>(`${instancePath(api, id)}/buckets`, {
    method: 'POST',
    headers: buildHeaders(api.token, api.tenantId),
    body: JSON.stringify({ name }),
    signal,
  })
}

export function updateSeaweedFSBucketLifecycle(
  api: SeaweedFSApi,
  id: string,
  bucketId: string,
  operation: 'delete' | 'restore' | 'erase',
  expectedRevision: number,
  signal: AbortSignal,
) {
  const base = `${instancePath(api, id)}/buckets/${encodeURIComponent(bucketId)}`
  const headers = buildHeaders(api.token, api.tenantId)
  if (operation === 'delete') {
    return sendWithoutResponse(`${base}?expectedRevision=${expectedRevision}`, {
      method: 'DELETE',
      headers,
      signal,
    })
  }
  return sendWithoutResponse(`${base}/${operation}`, {
    method: 'POST',
    headers: { ...headers, 'Content-Type': 'application/json' },
    body: JSON.stringify({ expectedRevision }),
    signal,
  })
}

export function rotateSeaweedFSBucketKey(
  api: SeaweedFSApi,
  id: string,
  bucketId: string,
  expectedRevision: number,
  signal: AbortSignal,
) {
  return sendWithoutResponse(
    `${instancePath(api, id)}/buckets/${encodeURIComponent(bucketId)}/rotate-credentials`,
    {
      method: 'POST',
      headers: { ...buildHeaders(api.token, api.tenantId), 'Content-Type': 'application/json' },
      body: JSON.stringify({ expectedRevision }),
      signal,
    },
  )
}

export async function revealSeaweedFSCredential(
  api: SeaweedFSApi,
  id: string,
  bucketId: string | null,
  signal: AbortSignal,
) {
  const base = instancePath(api, id) + (bucketId ? `/buckets/${encodeURIComponent(bucketId)}` : '')
  const result = await request(`${base}/credentials`, {
    headers: buildHeaders(api.token, api.tenantId),
    cache: 'no-store',
    signal,
  })
  if (!result.ok) throw new Error('The credential could not be retrieved.')
  return (await result.json()) as { accessKey: string; secretKey: string }
}

type ReadSeaweedFS = Pick<SeaweedFSInstance, 'id' | 'name' | 'revision'>

/**
 * Lets a command change the instance with this name only while it is still the given one, at the given revision;
 * otherwise the server answers 412. The value is the `ETag` that a read returns.
 */
const ifUnchanged = ({ id, revision }: ReadSeaweedFS) => ({ 'If-Match': `"${id}.${revision}"` })

/** What the user must confirm before the instance is deleted. */
export function fetchSeaweedFSDeletion(api: SeaweedFSApi, name: string, signal: AbortSignal) {
  return fetchJson<ResourceDeletionConnections>(`${instancePath(api, name)}/deletion`, {
    headers: buildHeaders(api.token, api.tenantId),
    signal,
  })
}

/** The server answers 409 when `confirmedConnections` no longer covers exactly the instance's connections. */
export function deleteSeaweedFS(
  api: SeaweedFSApi,
  instance: ReadSeaweedFS,
  confirmedConnections: string | null,
  signal: AbortSignal,
) {
  const query = confirmedConnections ? `?${new URLSearchParams({ confirmedConnections })}` : ''
  return sendWithoutResponse(`${instancePath(api, instance.name)}${query}`, {
    method: 'DELETE',
    headers: { ...buildHeaders(api.token, api.tenantId), ...ifUnchanged(instance) },
    signal,
  })
}

export function updateSeaweedFSTags(
  api: SeaweedFSApi,
  instance: ReadSeaweedFS,
  tags: string[],
  signal: AbortSignal,
) {
  return sendWithoutResponse(instancePath(api, instance.name), {
    method: 'PUT',
    headers: {
      ...buildHeaders(api.token, api.tenantId),
      ...ifUnchanged(instance),
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ tags }),
    signal,
  })
}

export function restoreSeaweedFS(api: SeaweedFSApi, instance: ReadSeaweedFS, signal: AbortSignal) {
  return sendJson<{ lostConnections: LostConnections }>(
    `${instancePath(api, instance.name)}/restore`,
    {
      method: 'POST',
      headers: { ...buildHeaders(api.token, api.tenantId), ...ifUnchanged(instance) },
      signal,
    },
  )
}

/** Ends the time to restore, so the instance and all its buckets are erased now. */
export function eraseSeaweedFS(api: SeaweedFSApi, instance: ReadSeaweedFS, signal: AbortSignal) {
  return sendWithoutResponse(`${instancePath(api, instance.name)}/erase`, {
    method: 'POST',
    headers: { ...buildHeaders(api.token, api.tenantId), ...ifUnchanged(instance) },
    signal,
  })
}
