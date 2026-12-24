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
import { useScopedQuery } from './useScopedQuery'
import { useResourceGroupChoices } from '../hooks/useResourceGroupChoices'
import { groupInterests } from '../realtime/resourceInterests'
import { useAppServices } from '../shell/AppContext'
import type { Permission } from '../shell/permissions'

interface Selection {
  groupId?: string
  isolationScopeId?: string
  deploymentTargetId?: string
  computeProfileId?: string
  storageProfileId?: string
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
  const group = selection.groupId || groups.items[0]?.id || ''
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
    retry: () => {
      void scopesQuery.refresh()
    },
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
  const compute = useScopedQuery({
    scope,
    key: eligibilityKeys.compute(resourceType, target),
    enabled: Boolean(target),
    ...interest,
    realtime: [...interest.realtime, { topic: 'compute-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        target,
        origin.credential(),
        api.tenantId,
        signal,
        resourceType,
      ),
  })
  const storage = useScopedQuery({
    scope,
    key: eligibilityKeys.storage(resourceType, target),
    enabled: Boolean(target),
    ...interest,
    realtime: [...interest.realtime, { topic: 'storage-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableStorageProfiles(
        api.baseUrl,
        resourceType,
        target,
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
  return {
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
