// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { eligibilityKeys } from './queryKeys'
import {
  fetchAvailableComputeProfiles,
  fetchAvailableStorageProfiles,
  fetchIsolationScopes,
} from '../api'
import { useApiScope } from './useApiScope'
import { useCluster } from './useCluster'
import { hasHealthyCurrentQueryData } from './hasHealthyCurrentQueryData'
import { isBlocking, requirement, type Requirement } from './requirements'
import { useRequestedGroup } from './useRequestedGroup'
import { useScopedQuery } from './useScopedQuery'
import { useResourceGroupChoices } from '../hooks/useResourceGroupChoices'
import { groupInterests } from '../realtime/resourceInterests'
import { useAppServices } from '../shell/AppContext'
import type { Permission } from '../shell/permissions'

interface Selection {
  groupId?: string
  isolationScopeId?: string
  computeProfileId?: string
  storageProfileId?: string
  /** The resource keeps no data, so it needs no storage profile. */
  withoutStorage?: boolean
}

/** The choices for creating a resource, only in groups that grant `permission`. */
export function useResourceChoices(
  api: { baseUrl: string; tenantId?: string; token?: string },
  resourceType: string,
  permission: Permission,
  selection: Selection,
  active = true,
) {
  const { tenant } = useAppServices()
  const origin = useApiScope(api)
  const scope = [api.baseUrl, api.tenantId]
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(api.tenantId),
    active,
    permits: (resourceGroupId) => tenant.can(permission, { resourceGroupId }),
  })
  const requestedGroup = useRequestedGroup()
  const group = selection.groupId || requestedGroup || groups.items[0]?.id || ''
  const interest = {
    active,
    realtime: groupInterests(api.tenantId, group || undefined),
    resourceGroupId: group || undefined,
  }
  const scopesQuery = useScopedQuery({
    scope,
    key: eligibilityKeys.scopes(group),
    enabled: Boolean(group),
    ...interest,
    load: (signal) =>
      fetchIsolationScopes(api.baseUrl, group, origin.credential(), api.tenantId, signal),
  })
  const scopes = {
    ...scopesQuery,
    items: (scopesQuery.resource ?? []).filter(
      (item) => item.resourceGroupId === group && item.lifecycle === 'active',
    ),
  }
  const isolation =
    selection.isolationScopeId || scopes.items.find((item) => item.isDefault)?.id || ''
  const cluster = useCluster(active)
  const compute = useScopedQuery({
    scope,
    key: eligibilityKeys.compute(resourceType),
    ...interest,
    realtime: [...interest.realtime, { topic: 'compute-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        resourceType,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const needsStorage = !selection.withoutStorage
  const storage = useScopedQuery({
    scope,
    enabled: needsStorage,
    key: eligibilityKeys.storage(resourceType),
    ...interest,
    realtime: [...interest.realtime, { topic: 'storage-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableStorageProfiles(
        api.baseUrl,
        resourceType,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const computeProfile =
    selection.computeProfileId ||
    compute.resource?.find((item) => item.isDefault)?.id ||
    (compute.resource?.length === 1 ? compute.resource[0].id : '')
  const profiles = storage.resource ?? []
  const storageProfile =
    selection.storageProfileId ||
    profiles.find((item) => item.isDefault)?.id ||
    (profiles.length === 1 ? profiles[0].id : '')
  const allowed =
    !cluster.paused &&
    [groups, scopes, compute, ...(needsStorage ? [storage] : [])].every((query) =>
      hasHealthyCurrentQueryData<unknown>(query),
    ) &&
    groups.items.some((item) => item.id === group) &&
    scopes.items.some((item) => item.id === isolation) &&
    Boolean(compute.resource?.some((item) => item.id === computeProfile)) &&
    (!needsStorage || profiles.some((item) => item.id === storageProfile))
  /** The same selection for requests that refer to resources by name; set when `allowed`. */
  const names = {
    resourceGroup: groups.items.find((item) => item.id === group)?.name ?? '',
    isolationScope: scopes.items.find((item) => item.id === isolation)?.name ?? '',
    computeProfile:
      compute.resource?.find((item) => item.id === computeProfile)?.technicalName ?? '',
    storageProfile: profiles.find((item) => item.id === storageProfile)?.technicalName ?? '',
  }
  /** `next` counts only once a valid choice was made in the field before it. */
  const after = (before: Requirement, chosen: string, next: () => Requirement): Requirement =>
    before.kind === 'ready' && chosen ? next() : { kind: 'waiting' }
  const groupState = requirement(groups, groups.items, group)
  const isolationState = after(groupState, group, () =>
    requirement(scopesQuery, scopes.items, isolation),
  )
  /** Why each choice is not possible yet; `RequirementNote` puts it into words. */
  const requirements: Record<'group' | 'isolation' | 'storage' | 'compute', Requirement> = {
    group: groupState,
    isolation: isolationState,
    storage: needsStorage ? requirement(storage, profiles, storageProfile) : { kind: 'ready' },
    compute: requirement(compute, compute.resource ?? [], computeProfile),
  }
  return {
    requirements,
    /** Groups exist, but none of them grants the permission. */
    groupsWithoutPermission: Boolean(groups.resource?.length && !groups.items.length),
    blocked: Object.values(requirements).some(isBlocking),
    refresh: () => {
      for (const query of [cluster, groups, scopes, compute, ...(needsStorage ? [storage] : [])])
        void query.refresh()
    },
    groups,
    scopes,
    cluster,
    compute,
    storage,
    group,
    isolation,
    computeProfile,
    storageProfile,
    profiles,
    names,
    allowed,
  }
}
