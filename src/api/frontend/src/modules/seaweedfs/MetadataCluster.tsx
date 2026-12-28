// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchPostgresCluster } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'

/**
 * A link to the PostgreSQL cluster that keeps the names and places of the files. The instance knows only its
 * ID, and it can be in a group that the reader does not see: the link then stays without the name.
 */
export function MetadataCluster({ id }: { id: string }) {
  const { api, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const cluster = useScopedQuery<PostgresCluster>({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'detail', id],
    resourceGroupId: (value) => value.resourceGroupId,
    realtime: resourceInterests('postgres', api.tenantId, id),
    load: (signal) => fetchPostgresCluster(api.baseUrl, id, credential(), api.tenantId, signal),
  })
  return (
    <a href={navigation.resourceHref({ resourceTypeId: 'pole/postgresql', resourceId: id })}>
      {cluster.resource?.name ?? 'PostgreSQL cluster'}
    </a>
  )
}
