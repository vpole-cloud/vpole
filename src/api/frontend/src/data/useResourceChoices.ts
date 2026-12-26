// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { eligibilityKeys } from './queryKeys'
import {
  fetchAvailableComputeProfiles,
  fetchAvailableDeploymentTargets,
  fetchAvailableStorageProfiles,
  fetchIsolationScopes,
} from '../api'
import { useApiScope } from './useApiScope'
import { hasHealthyCurrentQueryData } from './hasHealthyCurrentQueryData'
import { isBlocking, requirement, type Requirement } from './requirements'
import { useRequestedGroup } from './useRequestedGroup'
import { useScopedQuery } from './useScopedQuery'
import { useResourceGroupChoices } from '../hooks/useResourceGroupChoices'
import { groupInterests } from '../realtime/resourceInterests'
import type { RealtimeSubscription } from '../realtime/types'
import { useAppServices } from '../shell/AppContext'
import type { Permission } from '../shell/permissions'

interface Selection {
  groupId?: string
  isolationScopeId?: string
  deploymentTargetId?: string
  computeProfileId?: string
  storageProfileId?: string
}

/** Each other target is one more read, and the storage read asks the target's cluster. */
const maximumOtherTargets = 5

/**
 * The profiles of the selected target. When it has none, `elsewhere` holds the other targets that have
 * one: an empty list when no target does, and undefined while that is not known.
 */
function useTargetProfiles<T>({
  scope,
  target,
  others,
  interest,
  key,
  topic,
  load,
}: {
  scope: readonly unknown[]
  target: string
  others: string[]
  interest: { active: boolean; realtime: RealtimeSubscription[]; resourceGroupId?: string }
  key: (targetId: string) => readonly unknown[]
  topic: RealtimeSubscription
  load: (targetId: string, signal: AbortSignal) => Promise<T[]>
}) {
  const options = { scope, ...interest, realtime: [...interest.realtime, topic] }
  const query = useScopedQuery({
    ...options,
    key: key(target),
    enabled: Boolean(target),
    load: (signal) => load(target, signal),
  })
  const none = hasHealthyCurrentQueryData<T[]>(query) && !query.resource.length
  const search = useScopedQuery({
    ...options,
    key: [...key(target), 'elsewhere', others],
    enabled: none && others.length > 0 && others.length <= maximumOtherTargets,
    load: async (signal) => {
      const offered = await Promise.all(others.map((id) => load(id, signal)))
      return others.filter((_, index) => offered[index].length > 0)
    },
  })
  const elsewhere = !others.length
    ? []
    : hasHealthyCurrentQueryData<string[]>(search)
      ? search.resource
      : undefined
  return {
    query,
    elsewhere,
    refresh: () => {
      void query.refresh()
      void search.refresh()
    },
  }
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
  const targets = useScopedQuery({
    scope,
    key: eligibilityKeys.targets(resourceType, isolation, false),
    enabled: Boolean(group && isolation),
    ...interest,
    realtime: [
      ...interest.realtime,
      { topic: 'deployment-target-eligibility', tenantId: api.tenantId },
    ],
    load: (signal) =>
      fetchAvailableDeploymentTargets(
        api.baseUrl,
        isolation,
        origin.credential(),
        api.tenantId,
        signal,
        false,
        resourceType,
      ),
  })
  const target =
    selection.deploymentTargetId || (targets.resource?.length === 1 ? targets.resource[0].id : '')
  const others = (targets.resource ?? [])
    .filter((item) => item.id !== target)
    .map((item) => item.id)
  const profileChoices = { scope, target, others, interest }
  const computeChoices = useTargetProfiles({
    ...profileChoices,
    key: (targetId) => eligibilityKeys.compute(resourceType, targetId),
    topic: { topic: 'compute-eligibility', tenantId: api.tenantId },
    load: (targetId, signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        targetId,
        origin.credential(),
        api.tenantId,
        signal,
        resourceType,
      ),
  })
  const storageChoices = useTargetProfiles({
    ...profileChoices,
    key: (targetId) => eligibilityKeys.storage(resourceType, targetId),
    topic: { topic: 'storage-eligibility', tenantId: api.tenantId },
    load: (targetId, signal) =>
      fetchAvailableStorageProfiles(
        api.baseUrl,
        resourceType,
        targetId,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const { query: compute } = computeChoices
  const { query: storage } = storageChoices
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
    [groups, scopes, targets, compute, storage].every((query) =>
      hasHealthyCurrentQueryData<unknown>(query),
    ) &&
    groups.items.some((item) => item.id === group) &&
    scopes.items.some((item) => item.id === isolation) &&
    Boolean(targets.resource?.some((item) => item.id === target)) &&
    Boolean(compute.resource?.some((item) => item.id === computeProfile)) &&
    profiles.some((item) => item.id === storageProfile)
  /** The same selection for requests that refer to resources by name; set when `allowed`. */
  const names = {
    resourceGroup: groups.items.find((item) => item.id === group)?.name ?? '',
    isolationScope: scopes.items.find((item) => item.id === isolation)?.name ?? '',
    deploymentTarget: targets.resource?.find((item) => item.id === target)?.technicalName ?? '',
    computeProfile:
      compute.resource?.find((item) => item.id === computeProfile)?.technicalName ?? '',
    storageProfile: profiles.find((item) => item.id === storageProfile)?.technicalName ?? '',
  }
  const nameOf = (id: string) => targets.resource?.find((item) => item.id === id)?.displayName ?? id
  const profileRequirement = (
    { query, elsewhere }: typeof computeChoices | typeof storageChoices,
    selected: string,
  ) => {
    const state = requirement(query, query.resource ?? [], selected)
    return state.kind === 'missing' ? { ...state, elsewhere: elsewhere?.map(nameOf) } : state
  }
  /** `next` counts only once a valid choice was made in the field before it. */
  const after = (before: Requirement, chosen: string, next: () => Requirement): Requirement =>
    before.kind === 'ready' && chosen ? next() : { kind: 'waiting' }
  const groupState = requirement(groups, groups.items, group)
  const isolationState = after(groupState, group, () =>
    requirement(scopesQuery, scopes.items, isolation),
  )
  const targetState = after(isolationState, isolation, () =>
    requirement(targets, targets.resource ?? [], target),
  )
  /** Why each choice is not possible yet; `RequirementNote` puts it into words. */
  const requirements = {
    group: groupState,
    isolation: isolationState,
    target: targetState,
    storage: after(targetState, target, () => profileRequirement(storageChoices, storageProfile)),
    compute: after(targetState, target, () => profileRequirement(computeChoices, computeProfile)),
  }
  return {
    requirements,
    /** Groups exist, but none of them grants the permission. */
    groupsWithoutPermission: Boolean(groups.resource?.length && !groups.items.length),
    blocked: Object.values(requirements).some(isBlocking),
    refresh: () => {
      for (const query of [groups, scopes, targets]) void query.refresh()
      storageChoices.refresh()
      computeChoices.refresh()
    },
    groups,
    scopes,
    targets,
    compute,
    storage,
    group,
    isolation,
    target,
    computeProfile,
    storageProfile,
    profiles,
    names,
    allowed,
  }
}
