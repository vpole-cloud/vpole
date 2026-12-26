// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, buildHeaders, fetchJson } from '../../api/transport'
import type {
  AuditPageResult,
  AuditRecord,
  AuditRecordPage,
  PlatformAuditPeople,
  PlatformAuditRecord,
  TenantAuditFilter,
} from './types'

const pageSize = '50'

const historyQuery = (filter: TenantAuditFilter, after: string | undefined) => {
  const query = new URLSearchParams({ pageSize })
  for (const [name, value] of Object.entries(filter))
    if (typeof value === 'string' && value.trim()) query.set(name, value.trim())
  if (after) query.set('after', after)
  return query
}

export function auditApi(baseUrl: string, credential: () => string | undefined, tenantId?: string) {
  const read = async <TRecord>(
    path: string,
    query: URLSearchParams,
    signal: AbortSignal,
    // The platform history has no tenant context: it passes null, so its reads send no tenant header.
    tenant: string | null = tenantId ?? null,
  ): Promise<AuditPageResult<TRecord>> => {
    try {
      const page = await fetchJson<AuditRecordPage<TRecord>>(`${baseUrl}/api/v1${path}?${query}`, {
        headers: buildHeaders(credential(), tenant ?? undefined),
        signal,
      })
      return { kind: 'page', page }
    } catch (error) {
      if (error instanceof ApiError && error.status === 403) return { kind: 'denied' }
      // A cancelled or superseded read stays a cancellation, never an error on the page.
      if (signal.aborted || (error instanceof DOMException && error.name === 'AbortError'))
        throw new DOMException('Aborted', 'AbortError')
      // Server text never reaches the page.
      throw new ApiError('Activity is unavailable.', error instanceof ApiError ? error.status : 0)
    }
  }
  return {
    resource: (
      resourceType: string,
      resourceId: string,
      after: string | undefined,
      signal: AbortSignal,
      size = pageSize,
    ): Promise<AuditPageResult> => {
      const query = new URLSearchParams({ resourceType, resourceId, pageSize: size })
      if (after) query.set('after', after)
      return read<AuditRecord>('/audit-records/resource', query, signal)
    },
    tenant: (
      filter: TenantAuditFilter,
      after: string | undefined,
      signal: AbortSignal,
    ): Promise<AuditPageResult> =>
      read<AuditRecord>('/audit-records', historyQuery(filter, after), signal),
    platform: (
      filter: TenantAuditFilter,
      after: string | undefined,
      signal: AbortSignal,
    ): Promise<AuditPageResult<PlatformAuditRecord>> =>
      read<PlatformAuditRecord>(
        '/platform/audit-records',
        historyQuery(filter, after),
        signal,
        null,
      ),
    /** Who has an unexpired platform record, for the filter; a failure is the caller's to ignore. */
    people: (signal: AbortSignal): Promise<PlatformAuditPeople> =>
      fetchJson(`${baseUrl}/api/v1/platform/audit-records/people`, {
        headers: buildHeaders(credential()),
        signal,
      }),
  }
}
