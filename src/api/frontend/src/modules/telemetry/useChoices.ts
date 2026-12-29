// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { telemetryPermissions } from './permissions'
import type { TelemetryService } from './api'
import type { TelemetryDestination } from './types'
import { stateInterval, useTelemetryClient } from './useDestinations'

/** Where the telemetry of one service goes. */
export function useServiceTelemetry(service: TelemetryService, resourceGroupId: string) {
  const { tenant } = useAppServices()
  const { client, scope } = useTelemetryClient()
  return useScopedQuery({
    scope,
    key: ['telemetry', 'choices', 'service', service.resourceType, service.resourceId],
    enabled: tenant.can(telemetryPermissions.readChoice, { resourceGroupId }),
    interval: stateInterval,
    resourceGroupId,
    load: (signal) => client.choice(service, signal),
  })
}

/** The default of a group. `current` is null for a group without one. */
export function useGroupDefault(resourceGroupId: string) {
  const { tenant } = useAppServices()
  const { client, scope } = useTelemetryClient()
  return useScopedQuery({
    scope,
    key: ['telemetry', 'choices', 'group', resourceGroupId],
    enabled: tenant.can(telemetryPermissions.readChoice, { resourceGroupId }),
    interval: stateInterval,
    resourceGroupId,
    load: async (signal) => ({ current: await client.groupDefault(resourceGroupId, signal) }),
  })
}

/** Which services of a group follow its default, and which have a choice of their own. */
export function useGroupServices(resourceGroupId: string) {
  const { client, scope } = useTelemetryClient()
  return useScopedQuery({
    scope,
    key: ['telemetry', 'choices', 'services', resourceGroupId],
    interval: 60000,
    resourceGroupId,
    load: (signal) => client.groupServices(resourceGroupId, signal),
  })
}

const pageSize = 100

/** The destinations that the reader may choose, and how many others they see. */
export function useUsableDestinations() {
  const { tenant } = useAppServices()
  const { client, scope } = useTelemetryClient()
  const read = useScopedQuery({
    scope,
    key: ['telemetry', 'destinations', 'choices'],
    load: async (signal) => {
      const items: TelemetryDestination[] = []
      for (let pageNumber = 1; ; pageNumber++) {
        const page = await client.destinations(pageNumber, pageSize, signal)
        items.push(...page.items)
        if (!page.items.length || items.length >= page.totalCount) return items
      }
    },
  })
  const all = read.resource ?? []
  const items = all.filter(({ resourceGroupId }) =>
    tenant.can(telemetryPermissions.use, { resourceGroupId }),
  )
  return { read, items, others: all.length - items.length }
}
export type UsableDestinations = ReturnType<typeof useUsableDestinations>
