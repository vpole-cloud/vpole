// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson } from '../../api/transport'
import type { PaginatedResponse } from '../../types'
import type {
  FunctionApp,
  FunctionDetails,
  FunctionRelease,
  FunctionRun,
  UsageBucket,
} from './types'

const root = (base: string) => `${base}/api/v1/function-apps`
const one = (base: string, id: string) => `${root(base)}/${encodeURIComponent(id)}`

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
