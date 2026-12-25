// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  fetchAvailableDeploymentTargets,
  fetchAvailableStorageProfiles,
  fetchIsolationScopes,
} from '../../api'
import { eligibilityKeys } from '../../data/queryKeys'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'
import { deploymentStatus, isUnsettled } from '../operations/deploymentStatus'
import type { ObservedPods } from '../operations/useObservedPods'
import { ResourceEndpoints } from '../../ui/ResourceEndpoints'
import { ObservedPodDetails } from '../../ui/ResourceHealth'
import { postgresType } from './pages'

/** Where and how the database is deployed. Mount it only while it is open: it needs more reads. */
export function PostgresDeploymentDetails({
  cluster,
  pods,
  tags,
}: {
  cluster: PostgresCluster
  pods: ObservedPods
  tags: string[] | undefined
}) {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  const { placement, resourceGroupId } = cluster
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
  const targets = useScopedQuery({
    ...shared,
    key: eligibilityKeys.targets(postgresType, placement.isolationScopeId, false),
    realtime: [...realtime, { topic: 'deployment-target-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableDeploymentTargets(
        api.baseUrl,
        placement.isolationScopeId ?? undefined,
        origin.credential(),
        api.tenantId,
        signal,
        false,
        postgresType,
      ),
  })
  const storage = useScopedQuery({
    ...shared,
    key: eligibilityKeys.storage(postgresType, placement.deploymentTargetId),
    realtime: [...realtime, { topic: 'storage-eligibility', tenantId: api.tenantId }],
    load: (signal) =>
      fetchAvailableStorageProfiles(
        api.baseUrl,
        postgresType,
        placement.deploymentTargetId,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const facts: [name: string, value: string | number | null | undefined][] = [
    [
      'Cluster',
      targets.resource?.find((target) => target.id === placement.deploymentTargetId)?.displayName ??
        placement.deploymentTargetId,
    ],
    [
      'Isolation scope',
      scopes.resource?.find((scope) => scope.id === placement.isolationScopeId)?.name ??
        placement.isolationScopeId,
    ],
    [
      'Storage profile',
      storage.resource?.find((profile) => profile.id === cluster.spec.storageProfileId)
        ?.displayName ?? cluster.spec.storageProfileId,
    ],
    ['Operator', 'CloudNativePG'],
    ['Revision', cluster.revision],
    ['Generation', `${placement.observedGeneration} of ${placement.desiredGeneration} applied`],
    ['Operation', placement.desiredOperation],
    // The server's own word only where it adds the step of the work; see `PlacementSummary`.
    [
      'Last recorded server state',
      deploymentStatus(placement).kind === 'normal' && isUnsettled(placement)
        ? placement.status
        : null,
    ],
    ['Group tags', tags?.join(', ') || 'No tags'],
  ]
  return (
    <>
      <dl className="web-service-facts">
        {facts.map(
          ([name, value]) =>
            value != null && (
              <div key={name}>
                <dt>{name}</dt>
                <dd>{value}</dd>
              </div>
            ),
        )}
      </dl>
      <section aria-label="Observed pods">
        <h3>Pods</h3>
        <p className="field__hint">
          What Kubernetes reported
          {pods.result ? ` at ${new Date(pods.result.checkedAtUtc).toLocaleString()}` : ''}. It does
          not confirm that the database accepts connections.
        </p>
        <ObservedPodDetails pods={pods} retry />
      </section>
      <ResourceEndpoints resourceType={postgresType} resourceId={cluster.id} live />
    </>
  )
}
