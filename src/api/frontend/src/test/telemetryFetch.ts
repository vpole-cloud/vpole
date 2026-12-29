// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceTelemetry } from '../modules/telemetry/types'
import { jsonResponse } from './http'

/**
 * Answers what the pages of services and groups read about telemetry in a tenant without destinations, and
 * passes every other request to `fetch`.
 */
export function withoutTelemetry(
  fetch: (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>,
) {
  return (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://localhost')
    if ((init?.method ?? 'GET') !== 'GET') return fetch(input, init)
    if (url.pathname.endsWith('/telemetry/bindings'))
      return jsonResponse({
        resourceType: url.searchParams.get('resourceType')!,
        resourceId: url.searchParams.get('resourceId')!,
        canSend: { logs: true, metrics: true, traces: false },
        binding: null,
        effective: { kind: 'NotConfigured' },
        droppedWithoutHeader: null,
      } satisfies ResourceTelemetry)
    if (/\/telemetry\/group-defaults\/[^/]+$/.test(url.pathname))
      return jsonResponse({ code: 'telemetry.group-default-not-found' }, 404)
    if (url.pathname.endsWith('/telemetry/destinations'))
      return jsonResponse({ items: [], totalCount: 0, pageNumber: 1, pageSize: 100 })
    return fetch(input, init)
  }
}
