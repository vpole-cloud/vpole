// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupContentInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { fetchResourceEndpoints } from '../operations/api'
import { fetchGroupConnections } from '../resource-groups/api'
import { fetchConsumerSecretBindings } from '../secrets/api'
import { secretInterests } from '../secrets/realtime'
import { resourceConnectionPermissions } from '../operations/permissions'
import { fetchNetworksFrom } from './api'
import {
  connectionState,
  type ConnectedResource,
  type ConnectionReads,
  type ConnectionSource,
} from './model'
import { connectionInterests } from './realtime'

/** Everything that one application uses: its network connections and the Secrets that it may read. */
export function useConnectionReads<T extends { connections: readonly ConnectedResource[] }>(
  source: ConnectionSource,
  active: boolean,
  /** Finds the variables of the application for them. */
  join: (reads: ConnectionReads) => T,
) {
  const { api, tenant } = useAppServices()
  const { credential } = useApiScope(api)
  const { type, id, resourceGroupId } = source
  const scope = [api.baseUrl, api.tenantId]
  const networks = useScopedQuery({
    scope,
    key: ['connections', 'source', id],
    active,
    interval: 20000,
    realtime: connectionInterests(api.tenantId),
    load: (signal) =>
      fetchNetworksFrom(api.baseUrl, { type, id }, credential(), api.tenantId, signal),
  })
  // The list of one application has no names; the one of its group names both ends.
  const named = useScopedQuery({
    scope,
    key: ['resource-groups', 'connections', resourceGroupId],
    active,
    interval: 60000,
    realtime: groupContentInterests(api.tenantId, resourceGroupId),
    resourceGroupId,
    load: (signal) =>
      fetchGroupConnections(api.baseUrl, resourceGroupId, credential(), api.tenantId, signal),
  })
  const secretsKey = ['secrets', 'consumer-bindings', id]
  const secrets = useScopedQuery({
    scope,
    key: secretsKey,
    active,
    interval: 20000,
    realtime: secretInterests(api.tenantId, secretsKey),
    load: (signal) =>
      fetchConsumerSecretBindings(api.baseUrl, { type, id }, credential(), api.tenantId, signal),
  })
  // Neither list names the owner of a password whose network access is not there.
  const alone = networks.resource
    ? (secrets.resource ?? [])
        .flatMap(({ secret }) => secret.managedBy ?? [])
        .filter(
          ({ resourceId }) =>
            !networks.resource?.some((item) => item.destinationResourceId === resourceId),
        )
    : []
  const owners = useScopedQuery({
    scope,
    key: ['connections', 'owner-names', ...new Set(alone.map((owner) => owner.resourceId))],
    active,
    enabled: alone.length > 0,
    load: async (signal) => {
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
  })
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
      ? join({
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
    ['info', 'neutral'].includes(connectionState(connection, source).tone),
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
