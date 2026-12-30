// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import type { PaginatedResponse } from '../../types'
import type {
  FunctionApp,
  FunctionDetails,
  FunctionRelease,
  FunctionRun,
  FunctionSpec,
  UsageBucket,
} from './types'

const root = (base: string) => `${base}/api/v1/function-apps`
/** Reads and the retry of a run take the ID of the function; everything else takes its name. */
const one = (base: string, idOrName: string) => `${root(base)}/${encodeURIComponent(idOrName)}`

export function fetchFunctions(
  base: string,
  page: { pageNumber: number; pageSize: number; search?: string; resourceGroupId?: string },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = new URLSearchParams({
    pageNumber: String(page.pageNumber),
    pageSize: String(page.pageSize),
  })
  if (page.search?.trim()) query.set('search', page.search.trim())
  if (page.resourceGroupId) query.set('resourceGroupId', page.resourceGroupId)
  return fetchJson<PaginatedResponse<FunctionApp>>(`${root(base)}?${query}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

export const fetchFunction = (
  base: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) => fetchJson<FunctionDetails>(one(base, id), { headers: buildHeaders(token, tenantId), signal })

/** Every release, newest first. */
export const fetchFunctionReleases = (
  base: string,
  id: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<FunctionRelease[]>(`${one(base, id)}/revisions`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })

/** The hourly counts from the hour `fromUtc` on. */
export const fetchFunctionUsage = (
  base: string,
  id: string,
  fromUtc: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<{ buckets: UsageBucket[] }>(
    `${one(base, id)}/usage?${new URLSearchParams({ fromUtc })}`,
    { headers: buildHeaders(token, tenantId), signal },
  )

/** The most runs that the server returns. */
export const mostRuns = 200

/** The newest timer runs that the server keeps. */
export const fetchFunctionRuns = (
  base: string,
  id: string,
  failedOnly: boolean,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<FunctionRun[]>(
    `${one(base, id)}/invocations?${new URLSearchParams({
      take: String(mostRuns),
      ...(failedOnly && { failedOnly: 'true' }),
    })}`,
    { headers: buildHeaders(token, tenantId), signal },
  )

export const retryFunctionRun = (
  base: string,
  id: string,
  runId: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<{ invocationId: string; nextAttemptNumber: number }>(
    `${one(base, id)}/invocations/${encodeURIComponent(runId)}:retry`,
    { method: 'POST', headers: buildHeaders(token, tenantId), signal },
  )

/**
 * Starts a timer of the live release. The same key always means the same run. The server compares only the ID in
 * `If-Match`: a new release does not refuse the run, but another function that has the name now does.
 */
export const runFunctionTimer = (
  base: string,
  app: ReadFunction,
  handler: string,
  idempotencyKey: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  sendJson<{ invocationId: string }>(
    `${one(base, app.name)}/handlers/${encodeURIComponent(handler)}:run`,
    {
      method: 'POST',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(app) },
      body: JSON.stringify({ idempotencyKey }),
      signal,
    },
  )

type ReadFunction = Pick<FunctionApp, 'id' | 'name' | 'revision'>

/**
 * Lets a command change the function with this name only while it is still the given one, at the given release;
 * otherwise the server answers 412. The value is the `ETag` that a read returns.
 */
const ifUnchanged = ({ id, revision }: ReadFunction) => ({ 'If-Match': `"${id}.${revision}"` })

/** Creates the function with its first release, which starts at once. */
export const createFunction = (
  base: string,
  app: {
    name: string
    functionRoute: string
    resourceGroup: string
    spec: FunctionSpec
    tags: string[]
    placement: { isolationScope: string; computeProfile: string }
  },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  sendJson<{ functionAppId: string }>(root(base), {
    method: 'POST',
    headers: buildHeaders(token, tenantId),
    body: JSON.stringify(app),
    signal,
  })

/** Replaces everything that the function runs and its tags; the change becomes a new release. */
export const updateFunction = (
  base: string,
  app: ReadFunction,
  change: {
    spec: FunctionSpec
    tags: string[]
    /** Without it the function keeps its compute profile. */
    placement?: { computeProfile: string }
  },
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  sendJson<{ revisionNumber: number }>(one(base, app.name), {
    method: 'PUT',
    headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(app) },
    body: JSON.stringify(change),
    signal,
  })

/** Runs the newest configuration again as a new release. Also for a function that Git manages. */
export const redeployFunction = (
  base: string,
  app: ReadFunction,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  sendJson<{ revisionNumber: number }>(`${one(base, app.name)}/redeploy`, {
    method: 'POST',
    headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(app) },
    signal,
  })

/** What the user must confirm before the function is deleted. */
export const fetchFunctionDeletion = (
  base: string,
  name: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  fetchJson<ResourceDeletionConnections>(`${one(base, name)}/deletion`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })

/** The server answers 409 when `confirmedConnections` no longer covers exactly the connections of the function. */
export const deleteFunction = (
  base: string,
  app: ReadFunction,
  confirmedConnections: string | null,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) =>
  sendWithoutResponse(
    `${one(base, app.name)}${confirmedConnections ? `?${new URLSearchParams({ confirmedConnections })}` : ''}`,
    {
      method: 'DELETE',
      headers: { ...buildHeaders(token, tenantId), ...ifUnchanged(app) },
      signal,
    },
  )
