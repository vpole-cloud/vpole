// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchResourceGroup } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'

/** Names of the groups that the reader may see. */
export function useGroupNames() {
  const { api } = useAppServices()
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(api.tenantId),
  })
  return (id: string) => groups.items.find((group) => group.id === id)?.name
}

/** The name of one group. The pages of the services read the same answer for their heading. */
export function useGroupName(id: string) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  return useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'detail', id],
    realtime: groupInterests(api.tenantId, id),
    resourceGroupId: id,
    // The block opens after the page around it, which has just read the group.
    freshFor: 300000,
    load: (signal) => fetchResourceGroup(api.baseUrl, id, credential(), api.tenantId, signal),
  }).resource?.name
}
