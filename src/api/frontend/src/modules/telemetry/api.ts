// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { buildHeaders, fetchJson, sendJson, sendWithoutResponse } from '../../api/transport'
import type { PaginatedResponse } from '../../types'
import type {
  NewTelemetryDestination,
  TelemetryDestination,
  TelemetryDestinationSettings,
  TelemetryDestinationUsers,
} from './types'

type Read = Pick<TelemetryDestination, 'id' | 'revision'>

export function telemetryApi(
  baseUrl: string,
  credential: () => string | undefined,
  tenantId?: string,
) {
  const url = (path: string) => `${baseUrl}/api/v1/telemetry/${path}`
  const one = (id: string) => `destinations/${encodeURIComponent(id)}`
  const read = <T>(path: string, signal: AbortSignal) =>
    fetchJson<T>(url(path), { headers: buildHeaders(credential(), tenantId), signal })
  const write = <T>(path: string, method: 'POST' | 'PUT', body: unknown, signal: AbortSignal) =>
    sendJson<T>(url(path), {
      method,
      headers: buildHeaders(credential(), tenantId),
      body: JSON.stringify(body),
      signal,
    })
  return {
    destinations: (pageNumber: number, pageSize: number, signal: AbortSignal) =>
      read<PaginatedResponse<TelemetryDestination>>(
        `destinations?pageNumber=${pageNumber}&pageSize=${pageSize}`,
        signal,
      ),
    destination: (id: string, signal: AbortSignal) => read<TelemetryDestination>(one(id), signal),
    users: (id: string, pageNumber: number, pageSize: number, signal: AbortSignal) =>
      read<TelemetryDestinationUsers>(
        `${one(id)}/users?pageNumber=${pageNumber}&pageSize=${pageSize}`,
        signal,
      ),
    create: (body: NewTelemetryDestination, signal: AbortSignal) =>
      write<TelemetryDestination>('destinations', 'POST', body, signal),
    /** The same settings change nothing, but restore a removed access to their secrets. */
    update: ({ id, revision }: Read, settings: TelemetryDestinationSettings, signal: AbortSignal) =>
      write<TelemetryDestination>(one(id), 'PUT', { expectedRevision: revision, settings }, signal),
    remove: ({ id, revision }: Read, signal: AbortSignal) =>
      sendWithoutResponse(url(`${one(id)}?expectedRevision=${revision}`), {
        method: 'DELETE',
        headers: buildHeaders(credential(), tenantId),
        signal,
      }),
  }
}
