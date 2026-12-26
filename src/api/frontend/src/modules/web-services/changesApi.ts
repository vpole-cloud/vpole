// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson } from '../../api/transport'
import type { WebServiceChangeDetails, WebServiceChangePage } from './changeTypes'

const changesUrl = (base: string, serviceId: string) =>
  `${base}/api/v1/web-services/${encodeURIComponent(serviceId)}/changes`

export function fetchWebServiceChanges(
  base: string,
  serviceId: string,
  after?: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  const query = after ? `?${new URLSearchParams({ after })}` : ''
  return fetchJson<WebServiceChangePage>(changesUrl(base, serviceId) + query, {
    headers: buildHeaders(token, tenantId),
    signal,
  })
}

/** `changeId` is the ID of a build or a release, or `current` for the newest release. */
export function fetchWebServiceChange(
  base: string,
  serviceId: string,
  changeId: string,
  token?: string,
  tenantId?: string,
  signal?: AbortSignal,
) {
  return fetchJson<WebServiceChangeDetails>(
    `${changesUrl(base, serviceId)}/${encodeURIComponent(changeId)}`,
    { headers: buildHeaders(token, tenantId), signal },
  )
}
