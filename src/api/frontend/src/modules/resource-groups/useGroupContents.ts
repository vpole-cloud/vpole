// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { groupContentInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { kubernetesReason, workloadReason } from '../../ui/workloadReasons'
import { podErrors, type DeploymentStatus } from '../operations/deploymentStatus'
import type { ObservedWorkloadPod } from '../operations/types'
import type { ResourceRegistration } from '../../types'
import { fetchGroupConnections, fetchResourceGroupResources } from './api'
import { shortTime } from './shortTime'
import { groupMap, runs, type GroupConnection, type GroupItem } from './mapModel'
import type { ConnectedResource } from './types'
import { observedLimit, useResourceStates } from './useResourceStates'

/** The largest part of a group that the overview reads. */
export const overviewLimit = 200

const keyOf = (type: string, id: string) => `${type}:${id}`

export interface Problem {
  key: string
  title: string
  text: string
  action: { label: string; href: string } | null
}

/** What the overview of a group shows. The section with all resources needs only the connections. */
export function useGroupContents(groupId: string, section: string) {
  const { api, resourceTypes, navigation } = useAppServices()
  const origin = useApiScope(api)
  const shared = {
    scope: [api.baseUrl, api.tenantId],
    interval: 60000,
    realtime: groupContentInterests(api.tenantId, groupId),
    resourceGroupId: groupId,
  } as const
  const resources = useScopedQuery({
    ...shared,
    key: ['resource-groups', 'contents', groupId],
    enabled: section === 'overview',
    load: (signal) =>
      fetchResourceGroupResources(
        api.baseUrl,
        groupId,
        1,
        overviewLimit,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const connections = useScopedQuery({
    ...shared,
    key: ['resource-groups', 'connections', groupId],
    enabled: ['overview', 'resources'].includes(section),
    load: (signal) =>
      fetchGroupConnections(api.baseUrl, groupId, origin.credential(), api.tenantId, signal),
  })
  const registered = resources.resource?.items ?? []
  const all = (connections.resource?.items ?? []).filter(
    ({ status }) => !['Deleting', 'Suspended'].includes(status),
  )
  const connected = (resource: ResourceRegistration) =>
    all.filter(({ source, destination }) =>
      [source.resourceId, destination.resourceId].includes(resource.resourceId),
    ).length
  const states = useResourceStates({
    groupId,
    view: 'overview',
    resources: registered,
    // The map shows the resources with the most connections first, so they are also observed first.
    rank: connected,
    // Without the connections it is not known which 50 of many resources to observe.
    enabled:
      registered.length <= observedLimit || Boolean(connections.resource || connections.failure),
    refreshResources: resources.refresh,
  })
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    // Only the names of other groups are needed.
    enabled: all.some(({ source, destination }) =>
      [source.resourceGroupId, destination.resourceGroupId].some((id) => id !== groupId),
    ),
  })
  const describe = (type: string, id: string, name: string | null) => {
    const registration = resourceTypes.find((item) => item.id === type)
    return {
      key: keyOf(type, id),
      name: name || id,
      kind: registration?.label ?? type,
      type,
      href: registration ? navigation.resourceHref({ resourceTypeId: type, resourceId: id }) : null,
    }
  }
  const items: GroupItem[] = registered.map((resource) => ({
    ...describe(resource.resourceTypeId, resource.resourceId, resource.displayName),
    status: states.statusOf(resource),
    deleted: Boolean(resource.keptUntilUtc),
  }))
  const own = new Set(items.map((item) => item.key))
  const elsewhere = new Map<string, GroupItem>()
  const outside = ({ resourceType, resourceId, name, resourceGroupId }: ConnectedResource) => {
    const key = keyOf(resourceType, resourceId)
    if (own.has(key)) return
    elsewhere.set(key, {
      ...describe(resourceType, resourceId, name),
      status: null,
      // One of this group that is not among the resources read: it is on the map without a state.
      ...(resourceGroupId !== groupId && {
        otherGroup:
          groups.items.find((group) => group.id === resourceGroupId)?.name ?? 'another group',
      }),
    })
  }
  all.forEach(({ source, destination }) => {
    outside(source)
    outside(destination)
  })
  const links: GroupConnection[] = all.map((connection) => ({
    id: connection.id,
    name: connection.name,
    from: keyOf(connection.source.resourceType, connection.source.resourceId),
    to: keyOf(connection.destination.resourceType, connection.destination.resourceId),
    state:
      connection.status === 'Applied'
        ? 'works'
        : connection.status === 'Failed'
          ? 'failed'
          : 'pending',
    failureCode: connection.failureCode,
  }))
  const onMap = [...items.filter((item) => runs(item.type)), ...elsewhere.values()]
  const nameOf = (key: string) => onMap.find((item) => item.key === key)?.name ?? 'a resource'
  const problems: Problem[] = [
    ...registered.flatMap((resource, index) => {
      const { name, key } = items[index]
      const status = states.statusOf(resource)
      if (!status || !['danger', 'warning'].includes(status.tone)) return []
      return [
        {
          key,
          ...explain(name, status, resource, states.observationOf(resource)?.pods ?? []),
          action: openAction(items[index]),
        },
      ]
    }),
    ...links
      .filter((link) => link.state === 'failed')
      .map((link) => ({
        key: link.id,
        title: `${nameOf(link.from)} cannot reach ${nameOf(link.to)}`,
        text: `vPole could not set up the network between them. Reason: ${link.failureCode ?? 'not known'}. It tries again every minute.`,
        action: openAction(onMap.find((item) => item.key === link.from)),
      })),
  ]
  return {
    resources,
    connections,
    states,
    suspendedConnections: (connections.resource?.items ?? []).filter(
      ({ status }) => status === 'Suspended',
    ).length,
    connectionTotal: connections.resource?.totalCount ?? 0,
    /** Resources that run, with those of other groups that they are connected to. */
    onMap,
    others: items.filter((item) => !runs(item.type)),
    items,
    links,
    nameOf,
    problems,
    total: resources.resource?.totalCount ?? 0,
    map: groupMap(onMap, links),
  }
}
export type GroupContents = ReturnType<typeof useGroupContents>

const openAction = (item?: GroupItem) =>
  item?.href ? { label: `Open ${item.name}`, href: item.href } : null

/** What is wrong with a resource, and what vPole does about it. */
function explain(
  name: string,
  status: DeploymentStatus,
  { deployment, keptUntilUtc, resourceTypeId }: ResourceRegistration,
  pods: readonly ObservedWorkloadPod[],
) {
  if (status.label === 'Not ready') {
    const [code] = pods.flatMap(podErrors)
    return {
      title: `${name} is not ready`,
      text: code
        ? (kubernetesReason(code, { logs: resourceTypeId !== 'pole/seaweedfs' }) ??
          `${workloadReason(code)}.`)
        : 'An instance reports a problem.',
    }
  }
  const next = deployment?.retryNotBeforeUtc
    ? `tries again at ${shortTime(deployment.retryNotBeforeUtc)}`
    : 'keeps trying'
  // An attempt that runs has no code.
  const code = deployment?.failureCode ?? 'SeaweedFSAccessClosing'
  if (
    keptUntilUtc &&
    resourceTypeId === 'pole/seaweedfs' &&
    deployment?.desiredOperation === 'Apply' &&
    status.kind === 'retrying' &&
    code === 'SeaweedFSAccessClosing'
  )
    return {
      title: `${name} is deleted, but its S3 address is still open`,
      text: `Its gateway has not stopped yet, so applications may still reach its data. vPole ${next}.`,
    }
  return {
    title:
      deployment?.desiredOperation === 'Delete'
        ? `${name} could not be deleted`
        : keptUntilUtc
          ? `${name} is deleted, but it could not be stopped`
          : `The last change of ${name} was not deployed`,
    text: `Reason: ${deployment?.failureCode ?? 'not known'}. vPole ${status.kind === 'retrying' ? next : 'does not try again by itself'}.`,
  }
}
