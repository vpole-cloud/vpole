// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { eligibilityKeys } from '../../data/queryKeys'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { fetchIsolationScopes, fetchRuntimeCells } from './api'

export function useIsolationScopes(groupId: string, enabled = true) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  return useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.scopes(groupId),
    enabled,
    interval: 60000,
    realtime: groupInterests(api.tenantId, groupId),
    resourceGroupId: groupId,
    load: (signal) =>
      fetchIsolationScopes(api.baseUrl, groupId, origin.credential(), api.tenantId, signal),
  })
}
export type IsolationScopes = ReturnType<typeof useIsolationScopes>

/** The namespaces of the scopes. While one of them changes, both lists are read more often. */
export function useRuntimeCells(groupId: string, scopes: IsolationScopes) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const realtime = groupInterests(api.tenantId, groupId)
  const cells = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'runtime-cells', groupId],
    interval: 60000,
    realtime,
    resourceGroupId: groupId,
    load: (signal) =>
      fetchRuntimeCells(api.baseUrl, groupId, origin.credential(), api.tenantId, signal),
  })
  const changing =
    Boolean(scopes.resource?.some((scope) => scope.lifecycle === 'deleting')) ||
    Boolean(cells.resource?.some((cell) => ['provisioning', 'deleting'].includes(cell.state)))
  useVisibleRefresh(changing, scopes.refresh, 5000, realtime)
  useVisibleRefresh(changing, cells.refresh, 5000, realtime)
  return cells
}
export type RuntimeCells = ReturnType<typeof useRuntimeCells>
