// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, buildHeaders, fetchJson } from '../../api/transport'
import type { AuditPageResult, AuditRecordPage, TenantAuditFilter } from './types'

const pageSize = '50'

export function auditApi(baseUrl: string, credential: () => string | undefined, tenantId?: string) {
  const read = async (path: string, query: URLSearchParams, signal: AbortSignal) => {
    try {
      const page = await fetchJson<AuditRecordPage>(
        `${baseUrl}/api/v1/audit-records${path}?${query}`,
        {
          headers: buildHeaders(credential(), tenantId),
          signal,
        },
      )
      return { kind: 'page', page } satisfies AuditPageResult
    } catch (error) {
      if (error instanceof ApiError && error.status === 403)
        return { kind: 'denied' } satisfies AuditPageResult
      // A cancelled or superseded read stays a cancellation, never an error on the page.
      if (signal.aborted || (error instanceof DOMException && error.name === 'AbortError'))
        throw new DOMException('Aborted', 'AbortError')
      // Server text never reaches the page.
      throw new ApiError(
        'Activity is unavailable. Refresh to retry.',
        error instanceof ApiError ? error.status : 0,
      )
    }
  }
  return {
    resource: (
      resourceType: string,
      resourceId: string,
      after: string | undefined,
      signal: AbortSignal,
    ): Promise<AuditPageResult> => {
      const query = new URLSearchParams({ resourceType, resourceId, pageSize })
      if (after) query.set('after', after)
      return read('/resource', query, signal)
    },
    tenant: (
      filter: TenantAuditFilter,
      after: string | undefined,
      signal: AbortSignal,
    ): Promise<AuditPageResult> => {
      const query = new URLSearchParams({ pageSize })
      for (const [name, value] of Object.entries(filter))
        if (typeof value === 'string' && value.trim()) query.set(name, value.trim())
      if (after) query.set('after', after)
      return read('', query, signal)
    },
  }
}
