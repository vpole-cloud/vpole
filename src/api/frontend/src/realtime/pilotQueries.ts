// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { RealtimeChange } from './types'
import { matchesSecretQuery } from '../modules/secrets/realtime'
import { matchesDomainQuery } from '../modules/domains/realtime'
import { matchesConnectionQuery } from '../modules/connections/realtime'
import { matchesGitQuery } from '../modules/platform/gitRealtime'
import { queryObservationContext, isStorageContext } from './runtimeContext'
import { matchesEndpointQuery } from '../modules/operations/endpointRealtime'
import { matchesRuntimeQuery } from '../modules/operations/runtimeRealtime'
// Query parameters are provider owned; events invalidate metadata rather than inserting DTOs.
const sameResource = (id: unknown, event: RealtimeChange) =>
  !event.resourceId || id === event.resourceId
const sameGroup = (id: unknown, groupId?: string) => !groupId || !id || id === groupId
const metadataProviders = new Set(['web-services', 'postgres', 'redis', 'seaweedfs'])
/** What is known about one web service: the service, the list of its changes and one change. */
const webServiceReads = ['detail', 'changes', 'change']
const providerResourceTypes = {
  postgres: 'pole/postgresql',
  redis: 'pole/redis',
  seaweedfs: 'pole/seaweedfs',
} as const
function matchesOperations(key: readonly unknown[], event: RealtimeChange, resourceType?: string) {
  return (
    sameGroup(key[1], event.resourceGroupId) &&
    (!key[3] || sameResource(key[3], event)) &&
    (!resourceType || !key[2] || key[2] === resourceType)
  )
}
function matchesGroup(key: readonly unknown[], groupId?: string) {
  if (key[0] !== 'resource-groups') return false
  // Paginated group inventory and group-scoped registration inventory share a prefix.
  if (key[1] === 'choices' || (key[1] === 'inventory' && typeof key[2] !== 'string')) return true
  return (
    [
      'detail',
      'scopes',
      'runtime-cells',
      'resources',
      'contents',
      'connections',
      'inventory',
      'complete-inventory',
    ].includes(String(key[1])) && sameGroup(key[2], groupId)
  )
}
/** The compute profiles of the administration area. Its counts of use have no event of their own. */
function matchesPlatformCompute(key: readonly unknown[], event: RealtimeChange) {
  return (
    event.topic === 'compute-profiles' &&
    (key[1] === 'inventory' || (key[1] === 'detail' && sameResource(key[2], event)))
  )
}
export function matchesPilotQuery(
  key: readonly unknown[],
  event: RealtimeChange,
  meta?: Record<string, unknown>,
) {
  const [namespace, kind, resourceId] = key
  if (event.topic === 'tenant-members') return namespace === 'tenant-members'
  if (matchesEndpointQuery(key, event)) return true
  if (event.topic === 'storage-observations') {
    const context = queryObservationContext(undefined, key)
    return (
      meta?.privileged === true &&
      context !== undefined &&
      isStorageContext(context) &&
      context.targetId === event.resourceId &&
      (event.revision === undefined || context.connectionVersion === event.revision)
    )
  }
  if (event.topic === 'runtime-observations') return matchesRuntimeQuery(key, event)
  if (event.topic === 'search') return namespace === 'search'
  if (event.topic === 'git') return matchesGitQuery(key, event)
  if (event.topic === 'domains') return matchesDomainQuery(key, event)
  if (event.topic === 'resource-connections') return matchesConnectionQuery(key, event)
  if (event.topic === 'compute-eligibility')
    return namespace === 'eligibility' && kind === 'compute-profiles'
  if (event.topic === 'secrets') return matchesSecretQuery(key, event)
  if (event.topic === 'deployment-target-eligibility')
    return namespace === 'eligibility' && kind === 'deployment-targets'
  if (event.topic === 'storage-eligibility')
    return namespace === 'eligibility' && kind === 'storage-profiles'
  if (namespace === 'platform-cluster')
    return meta?.privileged === true && event.topic === 'deployment-targets'
  if (namespace === 'platform-compute')
    return meta?.privileged === true && matchesPlatformCompute(key, event)
  if (event.topic === 'storage-profiles' || event.topic === 'deployment-targets')
    return (
      meta?.privileged === true &&
      namespace === 'platform-storage' &&
      (kind === 'inventory' ||
        kind === 'coverage' ||
        (event.topic === 'deployment-targets' &&
          kind === 'discovery' &&
          sameResource(resourceId, event)))
    )
  if (event.topic === 'resource-groups' || event.topic === 'workspace-inventory') {
    const groupId =
      event.resourceGroupId ?? (event.topic === 'resource-groups' ? event.resourceId : undefined)
    if (namespace === 'overview' || matchesGroup(key, groupId)) return true
    if (namespace === 'eligibility') {
      // The state of the cluster does not depend on a group. Compute and storage profiles are shared
      // by several groups, so the group of a single observer cannot narrow that cache.
      return kind !== 'deployment-targets'
    }
    if (namespace === 'operations')
      return (
        sameGroup(key[1], groupId) &&
        (event.topic === 'resource-groups' || !key[3] || sameResource(key[3], event))
      )
    return (
      event.topic === 'workspace-inventory' &&
      metadataProviders.has(String(namespace)) &&
      (kind === 'inventory' ||
        (kind === 'detail' &&
          (event.resourceId
            ? resourceId === event.resourceId
            : sameGroup(meta?.resourceGroupId, groupId))))
    )
  }
  if (event.topic === 'postgres' || event.topic === 'redis' || event.topic === 'seaweedfs') {
    if (namespace === 'operations')
      return matchesOperations(key, event, providerResourceTypes[event.topic])
    // SeaweedFS bucket lists belong to their instance and change with its revision.
    return (
      namespace === event.topic &&
      (kind === 'inventory' ||
        ((kind === 'detail' || (event.topic === 'seaweedfs' && kind === 'buckets')) &&
          sameResource(resourceId, event)))
    )
  }
  if (event.topic === 'source-builds') {
    if (namespace === 'source-builds')
      return (
        kind === 'configurations' ||
        (['jobs', 'job'].includes(String(kind)) &&
          (!event.resourceId || resourceId === event.resourceId))
      )
    return (
      namespace === 'web-services' &&
      webServiceReads.includes(String(kind)) &&
      (!event.resourceId || resourceId === event.resourceId)
    )
  }
  if (event.topic === 'operations') {
    if (namespace === 'operations') return matchesOperations(key, event)
    // The resources of a group carry the states of their deployments.
    if (namespace === 'resource-groups')
      return (
        ['contents', 'resources'].includes(String(kind)) && sameGroup(key[2], event.resourceGroupId)
      )
    return (
      metadataProviders.has(String(namespace)) &&
      (namespace === 'web-services' ? webServiceReads : ['detail']).includes(String(kind)) &&
      sameResource(resourceId, event)
    )
  }
  if (event.topic === 'web-services' && namespace === 'operations')
    return matchesOperations(key, event, 'pole/web-service')
  return (
    event.topic === 'web-services' &&
    (namespace === 'overview' ||
      (namespace === 'web-services' &&
        (kind === 'inventory' ||
          (webServiceReads.includes(String(kind)) && sameResource(resourceId, event)))))
  )
}
