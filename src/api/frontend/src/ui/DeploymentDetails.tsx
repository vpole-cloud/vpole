// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchAvailableStorageProfiles, fetchIsolationScopes } from '../api'
import { eligibilityKeys } from '../data/queryKeys'
import { useApiScope } from '../data/useApiScope'
import { useScopedQuery } from '../data/useScopedQuery'
import { groupInterests } from '../realtime/resourceInterests'
import { useAppServices } from '../shell/AppContext'
import type { ResourcePlacement } from '../types'
import { deploymentStatus, isUnsettled } from '../modules/operations/deploymentStatus'
import type { ObservedPods } from '../modules/operations/useObservedPods'
import { isDeleted } from './deletion/retention'
import { Facts, type Fact } from './Facts'
import { ResourceEndpoints } from './ResourceEndpoints'
import { ObservedPodDetails } from './ResourceHealth'

/** How a resource with a disk is deployed. Mount it only while it is open: it needs more reads. */
export function DeploymentDetails({
  resourceType,
  resource: { id, lifecycle, resourceGroupId, revision, placement, storageProfileId },
  what,
  operator,
  pods,
  groupTags,
}: {
  resourceType: string
  resource: {
    id: string
    lifecycle: string
    resourceGroupId: string
    revision: number
    placement: ResourcePlacement
    storageProfileId: string
  }
  /** The resource in a sentence, such as "the database". */
  what: string
  /** The Kubernetes operator that runs the resource, if there is one. */
  operator?: string
  pods: ObservedPods
  groupTags: string[] | undefined
}) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const shared = {
    scope: [api.baseUrl, api.tenantId],
    resourceGroupId,
  }
  const realtime = groupInterests(api.tenantId, resourceGroupId)
  const scopes = useScopedQuery({
    ...shared,
    key: eligibilityKeys.scopes(resourceGroupId),
    realtime,
    load: (signal) =>
      fetchIsolationScopes(api.baseUrl, resourceGroupId, origin.credential(), api.tenantId, signal),
  })
  const storage = useScopedQuery({
    ...shared,
    key: eligibilityKeys.storage(resourceType),
    realtime: [...realtime, { topic: 'storage-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableStorageProfiles(
        api.baseUrl,
        resourceType,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const facts: Fact[] = [
    [
      'Isolation scope',
      scopes.resource?.find((scope) => scope.id === placement.isolationScopeId)?.name ??
        placement.isolationScopeId,
    ],
    [
      'Storage profile',
      storage.resource?.find((profile) => profile.id === storageProfileId)?.displayName ??
        storageProfileId,
    ],
    ['Operator', operator],
    ['Revision', revision],
    ['Generation', `${placement.observedGeneration} of ${placement.desiredGeneration} applied`],
    ['Operation', placement.desiredOperation],
    // The server's own word only where it adds the step of the work; see `PlacementSummary`.
    [
      'Last recorded server state',
      deploymentStatus(placement).kind === 'normal' && isUnsettled(placement)
        ? placement.status
        : null,
    ],
    ['Group tags', groupTags?.join(', ') || 'No tags'],
  ]
  return (
    <>
      <Facts facts={facts} />
      <section aria-label="Observed pods">
        <h3>Pods</h3>
        <p className="field__hint">
          What Kubernetes reported
          {pods.result ? ` at ${new Date(pods.result.checkedAtUtc).toLocaleString()}` : ''}. It does
          not confirm that {what} accepts connections.
        </p>
        <ObservedPodDetails pods={pods} retry />
      </section>
      {/* The server publishes no endpoints of a deleted resource. */}
      {!isDeleted({ lifecycle }) && (
        <ResourceEndpoints resourceType={resourceType} resourceId={id} live />
      )}
    </>
  )
}
