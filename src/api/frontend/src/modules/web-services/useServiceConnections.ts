// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupContentInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { fetchResourceEndpoints } from '../operations/api'
import { fetchGroupConnections } from '../resource-groups/api'
import { fetchConsumerSecretBindings } from '../secrets/api'
import { secretInterests } from '../secrets/realtime'
import { fetchServiceNetworks } from './connectionApi'
import { connectionInterests } from './connectionRealtime'
import { connectionState, serviceConnections } from './connections'
import { webServiceType } from './pages'
import { resourceConnectionPermissions } from './permissions'
import type { WebService } from './types'
import { useWebServiceQuery } from './useWebServiceQuery'

/** Everything that one service uses: its network connections and the Secrets that it may read. */
export function useServiceConnections(service: WebService, active: boolean) {
  const { api, tenant } = useAppServices()
  const { credential } = useApiScope(api)
  const { id, resourceGroupId } = service
  const networks = useWebServiceQuery(
    ['connections', 'source', id],
    (signal) => fetchServiceNetworks(api.baseUrl, id, credential(), api.tenantId, signal),
    { active, interval: 20000, realtime: connectionInterests(api.tenantId) },
  )
  // The list of one service has no names; the one of its group names both ends.
  const named = useWebServiceQuery(
    ['resource-groups', 'connections', resourceGroupId],
    (signal) =>
      fetchGroupConnections(api.baseUrl, resourceGroupId, credential(), api.tenantId, signal),
    {
      active,
      interval: 60000,
      realtime: groupContentInterests(api.tenantId, resourceGroupId),
      resourceGroupId,
    },
  )
  const secretsKey = ['secrets', 'consumer-bindings', id]
  const secrets = useWebServiceQuery(
    secretsKey,
    (signal) =>
      fetchConsumerSecretBindings(
        api.baseUrl,
        { type: webServiceType, id },
        credential(),
        api.tenantId,
        signal,
      ),
    { active, interval: 20000, realtime: secretInterests(api.tenantId, secretsKey) },
  )
  // Neither list names the owner of a password whose network access is not there.
  const alone = networks.resource
    ? (secrets.resource ?? [])
        .flatMap(({ secret }) => secret.managedBy ?? [])
        .filter(
          ({ resourceId }) =>
            !networks.resource?.some((item) => item.destinationResourceId === resourceId),
        )
    : []
  const owners = useWebServiceQuery(
    ['connections', 'owner-names', ...new Set(alone.map((owner) => owner.resourceId))],
    async (signal) => {
      const found = await Promise.allSettled(
        alone.map(async ({ resourceType, resourceId }) => {
          const { displayName } = await fetchResourceEndpoints(
            api.baseUrl,
            resourceType,
            resourceId,
            credential(),
            api.tenantId,
            signal,
          )
          return [resourceId, displayName] as const
        }),
      )
      // The name of its Secret stands in for a resource that this reader may not see.
      return found.flatMap((item) => (item.status === 'fulfilled' ? [item.value] : []))
    },
    { active, enabled: alone.length > 0 },
  )
  // A member of selected groups does not see a connection to another group.
  const seesAll = tenant.can(resourceConnectionPermissions.read)
  const listed = networks.resource && secrets.resource
  const [everKnown, setEverKnown] = useState(false)
  if (!everKnown && listed && (!alone.length || owners.resource || owners.failure))
    setEverKnown(true)
  // Only the first answer waits for the names. Later the list must not go away, because a command can be running in
  // it: a new password is often read before its new connection.
  const known =
    everKnown && networks.resource && secrets.resource
      ? serviceConnections(service, {
          networks: networks.resource,
          secrets: secrets.resource,
          names: new Map([
            ...(owners.resource ?? []),
            ...(named.resource?.items ?? []).map(
              ({ destination }) => [destination.resourceId, destination.name] as const,
            ),
          ]),
          seesAll,
        })
      : null
  const moving = known?.connections.some((connection) =>
    ['info', 'neutral'].includes(connectionState(connection, service.placement).tone),
  )
  const refresh = async () => {
    await Promise.all([networks.refresh(), secrets.refresh(), named.refresh()])
  }
  useVisibleRefresh(active && Boolean(moving), refresh, 2500, connectionInterests(api.tenantId))
  return {
    known,
    seesAll,
    failure: networks.failure || secrets.failure,
    refresh,
  }
}
