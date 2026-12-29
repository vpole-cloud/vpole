// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { telemetryApi } from './api'
import type { TelemetryDestination } from './types'

/** No event announces a new delivery state. vPole reads the collector this often, so a page does too. */
export const stateInterval = 30000

/** The requests of the module in the scope of the signed-in user and the active tenant. */
export function useTelemetryClient() {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  return {
    scope: [api.baseUrl, api.tenantId] as const,
    client: telemetryApi(api.baseUrl, origin.credential, api.tenantId),
  }
}

export function useDestinationsPage(pageNumber: number, pageSize: number) {
  const { client, scope } = useTelemetryClient()
  return useScopedQuery({
    scope,
    key: ['telemetry', 'destinations', 'page', pageNumber, pageSize],
    interval: stateInterval,
    keepPrevious: true,
    load: (signal) => client.destinations(pageNumber, pageSize, signal),
  })
}

export function useDestination(id: string) {
  const { client, scope } = useTelemetryClient()
  return useScopedQuery<TelemetryDestination>({
    scope,
    key: ['telemetry', 'destinations', 'one', id],
    interval: stateInterval,
    resourceGroupId: (destination) => destination.resourceGroupId,
    load: (signal) => client.destination(id, signal),
  })
}

export function useDestinationUsers(id: string, pageNumber: number, pageSize: number) {
  const { client, scope } = useTelemetryClient()
  return useScopedQuery({
    scope,
    key: ['telemetry', 'destinations', 'users', id, pageNumber, pageSize],
    interval: 60000,
    keepPrevious: true,
    load: (signal) => client.users(id, pageNumber, pageSize, signal),
  })
}
