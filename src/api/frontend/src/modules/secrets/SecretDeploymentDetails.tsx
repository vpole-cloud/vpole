// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchAvailableDeploymentTargets, fetchIsolationScopes } from '../../api'
import { eligibilityKeys } from '../../data/queryKeys'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import type { AvailableDeploymentTarget, SecretMetadata } from '../../types'
import { DataTable, StatusBadge } from '../../ui/components'
import { deliveryWords } from './delivery'
import { useSecretQuery } from './queries'
import { SecretUserName } from './SecretUser'
import type { GroupResources, SecretDeliveries } from './useSecretDeliveries'

/** Internal details of a Secret and of each delivery. Mount it only while it is open: it needs more reads. */
export function SecretDeploymentDetails({
  secret,
  deliveries,
  resources,
}: {
  secret: SecretMetadata
  deliveries: SecretDeliveries
  resources: GroupResources
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const { id, resourceGroupId, isolationScopeId } = secret
  const scopes = useSecretQuery(
    eligibilityKeys.scopes(resourceGroupId),
    (token, signal) =>
      fetchIsolationScopes(api.baseUrl, resourceGroupId, token, api.tenantId, signal),
    { resourceGroupId },
  )
  const users = (deliveries.users ?? []).filter((user) => user.deliveries.length)
  const types = [...new Set(users.map((user) => user.binding.consumerType))].sort()
  const targets = useSecretQuery(
    ['secrets', 'projection-targets', id, isolationScopeId, types],
    async (_token, signal) => {
      const result: AvailableDeploymentTarget[] = []
      for (const type of types)
        result.push(
          ...(await fetchAvailableDeploymentTargets(
            api.baseUrl,
            isolationScopeId,
            credential(),
            api.tenantId,
            signal,
            false,
            type,
          )),
        )
      return result
    },
    { enabled: types.length > 0, resourceGroupId },
  )
  const facts: [name: string, value: string | number][] = [
    [
      'Isolation scope',
      scopes.resource?.find((scope) => scope.id === isolationScopeId)?.name ?? isolationScopeId,
    ],
    ['Version of the values', secret.currentVersion],
    ['Revision', secret.revision],
    ['Created', new Date(secret.createdAtUtc).toLocaleString()],
    ['Last changed', new Date(secret.updatedAtUtc).toLocaleString()],
  ]
  return (
    <>
      <dl className="web-service-facts">
        {facts.map(([name, value]) => (
          <div key={name}>
            <dt>{name}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
      <section aria-label="Deliveries">
        <h3>Deliveries</h3>
        {users.length ? (
          <DataTable
            label="Deliveries"
            items={users.flatMap((user) =>
              user.deliveries.map((delivery) => ({ user, ...delivery })),
            )}
            itemKey={(item) => item.deploymentId}
            columns={[
              {
                id: 'resource',
                label: 'Resource',
                render: ({ user }) => <SecretUserName user={user} resources={resources} />,
              },
              {
                id: 'state',
                label: 'Status',
                render: ({ state, failureCode }) => (
                  <>
                    <StatusBadge tone={deliveryWords[state].tone}>
                      {deliveryWords[state].label}
                    </StatusBadge>
                    {failureCode && <p className="field__hint">{failureCode}</p>}
                  </>
                ),
              },
              {
                id: 'versions',
                label: 'Version',
                render: ({ version }) =>
                  `${version ?? 'None'} of ${secret.currentVersion} delivered`,
              },
              {
                id: 'attempt',
                label: 'Last attempt',
                render: ({ projection }) =>
                  projection?.lastAttemptAtUtc
                    ? new Date(projection.lastAttemptAtUtc).toLocaleString()
                    : 'Not yet',
              },
              {
                id: 'cluster',
                label: 'Cluster',
                render: ({ projection }) =>
                  projection
                    ? (targets.resource?.find(
                        (target) => target.id === projection.deploymentTargetId,
                      )?.displayName ?? projection.deploymentTargetId)
                    : '—',
              },
              {
                id: 'deployment',
                label: 'Deployment ID',
                render: ({ deploymentId }) => <code>{deploymentId}</code>,
              },
            ]}
          />
        ) : (
          <p className="field__hint">Nothing is delivered to a cluster.</p>
        )}
      </section>
    </>
  )
}
