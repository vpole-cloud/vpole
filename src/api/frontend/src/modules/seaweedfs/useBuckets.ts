// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { listSeaweedFSBuckets } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { SeaweedFSInstance } from './types'

/** All buckets of an instance, also those that wait for their deletion. The API has no read of a single one. */
export function useBuckets({ id, resourceGroupId }: SeaweedFSInstance) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  return useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'buckets', id],
    resourceGroupId,
    realtime: resourceInterests('seaweedfs', api.tenantId, id),
    interval: 15000,
    load: (signal) => listSeaweedFSBuckets({ ...api, token: credential() }, id, signal),
  })
}
