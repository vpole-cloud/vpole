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

/**
 * The version of the choice of a service or of the default of a group, as the server compares it. Without a
 * choice it is the ID of the service or group at revision 0, so only one of two first choices is accepted.
 */
export const versionOf = (choice: Read | null, ownerId: string) =>
  choice ? `"${choice.id}.${choice.revision}"` : `"${ownerId}.0"`

export function telemetryApi(
  baseUrl: string,
  credential: () => string | undefined,
  tenantId?: string,
) {
  const url = (path: string) => `${baseUrl}/api/v1/telemetry/${path}`
  const one = (id: string) => `destinations/${encodeURIComponent(id)}`
  const read = <T>(path: string, signal: AbortSignal) =>
    fetchJson<T>(url(path), { headers: buildHeaders(credential(), tenantId), signal })
  const headers = (version?: string): Record<string, string> => ({
    ...buildHeaders(credential(), tenantId),
    ...(version ? { 'If-Match': version } : {}),
  })
  const write = <T>(
    path: string,
    method: 'POST' | 'PUT',
    body: unknown,
    signal: AbortSignal,
    version?: string,
  ) =>
    sendJson<T>(url(path), {
      method,
      headers: headers(version),
      body: JSON.stringify(body),
      signal,
    })
  const remove = (path: string, signal: AbortSignal, version?: string) =>
    sendWithoutResponse(url(path), {
      method: 'DELETE',
      headers: headers(version),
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
    /** Without a destination the service sends nothing. See `versionOf` for the version. */
    choose: (
      { resourceType, resourceId }: TelemetryService,
      version: string,
      choice: TelemetryDestinationChoice | null,
      signal: AbortSignal,
    ) =>
      write<ResourceTelemetry>(
        'bindings',
        'PUT',
        {
          resourceType,
          resourceId,
          delivery: choice ? { kind: 'Destination', ...choice } : { kind: 'OptedOut' },
        },
        signal,
        version,
      ),
    followGroup: (service: TelemetryService, version: string, signal: AbortSignal) =>
      remove(binding(service), signal, version),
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
      version: string,
      delivery: TelemetryDestinationChoice,
      signal: AbortSignal,
    ) => write<TelemetryGroupDefault>(groupDefault(groupId), 'PUT', { delivery }, signal, version),
    removeGroupDefault: (groupId: string, version: string, signal: AbortSignal) =>
      remove(groupDefault(groupId), signal, version),
  }
}
