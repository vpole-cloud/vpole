// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchResourceGroups } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { groupInterests } from '../../realtime/resourceInterests'

type Api = { baseUrl: string; token?: string; tenantId?: string }
export function useResourceGroupInventory(
  api: Api,
  pageNumber: number,
  pageSize: number,
  search = '',
  enabled = true,
  active = true,
) {
  const origin = useApiScope(api)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'inventory', pageNumber, pageSize, search],
    keepPrevious: true,
    enabled: enabled && Boolean(api.tenantId),
    active,
    realtime: groupInterests(api.tenantId),
    load: (signal) =>
      fetchResourceGroups(api.baseUrl, origin.credential(), api.tenantId, signal, {
        pageNumber,
        pageSize,
        search,
      }),
  })
  return {
    ...query,
    items: query.resource?.items ?? [],
    page: query.resource,
    isCurrentPage: query.isCurrent,
  }
}
