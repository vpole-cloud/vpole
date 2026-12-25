// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useLayoutEffect } from 'react'
import { fetchResourceGroups, fetchWebServices } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import type { OverviewData } from '../../types'
import { groupInterests } from '../../realtime/resourceInterests'

interface UseOverviewDataOptions {
  apiBaseUrl: string
  token?: string
  tenantId?: string
  enabled: boolean
}
const emptyOverview: OverviewData = { resourceGroups: [], webServices: [] }
export function useOverviewData({ apiBaseUrl, token, tenantId, enabled }: UseOverviewDataOptions) {
  const origin = useApiScope({ baseUrl: apiBaseUrl, token, tenantId })
  const overview = useScopedQuery({
    scope: [apiBaseUrl, tenantId],
    key: ['overview'],
    enabled,
    interval: enabled ? 20000 : false,
    realtime: [...groupInterests(tenantId), { topic: 'web-services', tenantId }],
    load: async (signal) => {
      const [groups, services] = await Promise.all([
        fetchResourceGroups(apiBaseUrl, origin.credential(), tenantId, signal),
        fetchWebServices(apiBaseUrl, origin.credential(), tenantId, signal),
      ])
      return { resourceGroups: groups.items, webServices: services.items }
    },
  })
  const client = origin.session.client
  const queryKey = JSON.stringify(overview.queryKey)
  useLayoutEffect(() => {
    if (!enabled) void client.cancelQueries({ queryKey: JSON.parse(queryKey), exact: true })
  }, [client, enabled, queryKey])
  return {
    resource: overview.resource,
    isCurrent: overview.isCurrent,
    status: overview.status,
    error: overview.error,
    failure: overview.failure,
    isUnconfirmed: overview.isUnconfirmed,
    refresh: overview.refresh,
    data: overview.resource ?? emptyOverview,
  }
}
