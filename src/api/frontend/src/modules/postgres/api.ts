// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import type { LostConnections, ResourceDeletionConnections } from '../../data/resourceDeletion'
import type { PaginatedResponse } from '../../types'
import type {
  PostgresCluster,
  PostgresCredentialValues,
  PostgresCapabilities,
  PostgresInput,
  PostgresUpdateInput,
  PostgresManagedDatabaseCandidate,
} from './types'

export async function fetchPostgresClusters(
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  pageNumber = 1,
  pageSize = 8,
) {
  const query = new URLSearchParams({ pageNumber: String(pageNumber), pageSize: String(pageSize) })
  return fetchJson<PaginatedResponse<PostgresCluster>>(`${apiBaseUrl}/api/v1/postgres/?${query}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

export async function fetchPostgresCluster(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<PostgresCluster>(`${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(id)}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

export async function fetchPostgresCapabilities(
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<PostgresCapabilities>(`${apiBaseUrl}/api/v1/postgres/supported-versions`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

export async function createPostgresCluster(
  apiBaseUrl: string,
  input: PostgresInput,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<Pick<PostgresCluster, 'id' | 'placement'>>(`${apiBaseUrl}/api/v1/postgres/`, {
    method: 'POST',
    headers: buildHeaders(token, tenantId),
    body: JSON.stringify(input),
    signal,
  })
}

type ReadPostgresCluster = Pick<PostgresCluster, 'id' | 'name' | 'revision'>

/**
 * Lets a command change the database with this name only while it is still the given one, at the given revision;
 * otherwise the server answers 412. The value is the `ETag` that a read returns.
 */
const ifUnchanged = ({ id, revision }: ReadPostgresCluster) => ({
  'If-Match': `"${id}.${revision}"`,
})

export async function updatePostgresCluster(
  apiBaseUrl: string,
  cluster: ReadPostgresCluster,
  input: PostgresUpdateInput,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<Pick<PostgresCluster, 'id' | 'placement'>>(
    `${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(cluster.name)}`,
    {
      method: 'PUT',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(cluster) },
      body: JSON.stringify(input),
      signal,
    },
  )
}

/** What the user must confirm before the database is deleted. */
export async function fetchPostgresClusterDeletion(
  apiBaseUrl: string,
  name: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<ResourceDeletionConnections>(
    `${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(name)}/deletion`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}

/** The server answers 409 when `confirmedConnections` no longer covers exactly the database's connections. */
export async function deletePostgresCluster(
  apiBaseUrl: string,
  cluster: ReadPostgresCluster,
  confirmedConnections: string | null,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = confirmedConnections ? `?${new URLSearchParams({ confirmedConnections })}` : ''
  return sendWithoutResponse(
    `${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(cluster.name)}${query}`,
    {
      method: 'DELETE',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(cluster) },
      signal,
    },
  )
}

const retentionPath = (apiBaseUrl: string, cluster: ReadPostgresCluster, operation: string) =>
  `${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(cluster.name)}/${operation}`

/**
 * Starts a deleted database again, with its data and connections. The server answers 412 when the database has another
 * version by then.
 */
export function restorePostgresCluster(
  apiBaseUrl: string,
  cluster: ReadPostgresCluster,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<{ lostConnections: LostConnections }>(
    retentionPath(apiBaseUrl, cluster, 'restore'),
    {
      method: 'POST',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(cluster) },
      signal,
    },
  )
}

/** Ends the time to restore, so the data is erased now. */
export function erasePostgresCluster(
  apiBaseUrl: string,
  cluster: ReadPostgresCluster,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendWithoutResponse(retentionPath(apiBaseUrl, cluster, 'erase'), {
    method: 'POST',
    headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(cluster) },
    signal,
  })
}

export async function fetchPostgresConnectionString(
  apiBaseUrl: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<PostgresCredentialValues>(
    `${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(id)}/connection-string`,
    {
      headers: buildHeaders(token, tenantId),
      signal,
      cache: 'no-store',
    },
  )
}

export async function rotatePostgresPassword(
  apiBaseUrl: string,
  id: string,
  password: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return sendJson<Pick<PostgresCluster, 'id' | 'placement'>>(
    `${apiBaseUrl}/api/v1/postgres/${encodeURIComponent(id)}/password`,
    {
      method: 'PATCH',
      headers: buildHeaders(token, tenantId),
      body: JSON.stringify({ password }),
      signal,
    },
  )
}

export const fetchPostgresManagedDatabaseCandidates = (
  apiBaseUrl: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<PostgresManagedDatabaseCandidate[]>(
    `${apiBaseUrl}/api/v1/postgres/managed-database-candidates`,
    { headers: buildHeaders(token, tenantId), signal },
  )
