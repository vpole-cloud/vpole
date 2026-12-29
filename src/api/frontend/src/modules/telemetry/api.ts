// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  ApiError,
  buildHeaders,
  fetchJson,
  sendJson,
  sendWithoutResponse,
} from '../../api/transport'
import type { PaginatedResponse } from '../../types'
import type {
  NewTelemetryDestination,
  ResourceTelemetry,
  TelemetryDestination,
  TelemetryDestinationChoice,
  TelemetryDestinationSettings,
  TelemetryDestinationUsers,
  TelemetryGroupDefault,
  TelemetryGroupServices,
} from './types'

/** The service that a choice belongs to. */
export interface TelemetryService {
  resourceType: string
  resourceId: string
}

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
  const remove = (path: string, signal: AbortSignal) =>
    sendWithoutResponse(url(path), {
      method: 'DELETE',
      headers: buildHeaders(credential(), tenantId),
      signal,
    })
  const groupDefault = (groupId: string) => `group-defaults/${encodeURIComponent(groupId)}`
  const binding = ({ resourceType, resourceId }: TelemetryService) =>
    `bindings?${new URLSearchParams({ resourceType, resourceId })}`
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
      remove(`${one(id)}?expectedRevision=${revision}`, signal),
    choice: (service: TelemetryService, signal: AbortSignal) =>
      read<ResourceTelemetry>(binding(service), signal),
    /** Without a destination the service sends nothing. The revision is 0 without an earlier choice. */
    choose: (
      { resourceType, resourceId }: TelemetryService,
      expectedRevision: number,
      choice: TelemetryDestinationChoice | null,
      signal: AbortSignal,
    ) =>
      write<ResourceTelemetry>(
        'bindings',
        'PUT',
        {
          resourceType,
          resourceId,
          expectedRevision,
          delivery: choice ? { kind: 'Destination', ...choice } : { kind: 'OptedOut' },
        },
        signal,
      ),
    followGroup: (service: TelemetryService, expectedRevision: number, signal: AbortSignal) =>
      remove(`${binding(service)}&expectedRevision=${expectedRevision}`, signal),
    /** Null for a group without a default. */
    groupDefault: (groupId: string, signal: AbortSignal) =>
      read<TelemetryGroupDefault>(groupDefault(groupId), signal).catch((error: unknown) => {
        if (error instanceof ApiError && error.code === 'telemetry.group-default-not-found')
          return null
        throw error
      }),
    groupServices: (groupId: string, signal: AbortSignal) =>
      read<TelemetryGroupServices>(`${groupDefault(groupId)}/services`, signal),
    setGroupDefault: (
      groupId: string,
      expectedRevision: number,
      delivery: TelemetryDestinationChoice,
      signal: AbortSignal,
    ) =>
      write<TelemetryGroupDefault>(
        groupDefault(groupId),
        'PUT',
        { expectedRevision, delivery },
        signal,
      ),
    removeGroupDefault: (groupId: string, expectedRevision: number, signal: AbortSignal) =>
      remove(`${groupDefault(groupId)}?expectedRevision=${expectedRevision}`, signal),
  }
}
