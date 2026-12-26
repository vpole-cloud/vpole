// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchCluster } from '../api'
import { useAppServices } from '../shell/AppContext'
import { hasHealthyCurrentQueryData } from './hasHealthyCurrentQueryData'
import { eligibilityKeys } from './queryKeys'
import { useApiScope } from './useApiScope'
import { useScopedQuery } from './useScopedQuery'

/** What a tenant may know about the cluster. `paused` is true only when the server said so. */
export function useCluster(active = true) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const query = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.cluster,
    active,
    realtime: [{ topic: 'deployment-target-eligibility', tenantId: api.tenantId }],
    load: (signal) => fetchCluster(api.baseUrl, origin.credential(), api.tenantId, signal),
  })
  return {
    ...query,
    paused: hasHealthyCurrentQueryData(query) && !query.resource.acceptsWorkloads,
  }
}
