// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson } from '../../api/transport'
import type { PaginatedResponse } from '../../types'
import type { SearchHit } from './overviewTypes'

export async function searchResources(
  apiBaseUrl: string,
  query: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
  pageNumber = 1,
) {
  const params = new URLSearchParams({
    query: query.trim(),
    pageNumber: String(pageNumber),
    pageSize: '20',
  })
  return fetchJson<PaginatedResponse<SearchHit>>(`${apiBaseUrl}/api/v1/search?${params}`, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}
