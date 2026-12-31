// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, deletePostgresCluster, fetchPostgresClusterDeletion } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'
import type { ManagedDatabaseOwners } from './types'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { DeletionConnectionsState } from '../../ui/DeletionConnections'

/** Who keeps data in this database, so that it cannot be deleted. */
function Owners({ problem }: { problem: ApiError['problem'] }) {
  const { navigation } = useAppServices()
  if (problem?.code !== 'postgres.managed-database-dependency') return null
  const { resources, hiddenResourceCount: hidden } = problem as unknown as ManagedDatabaseOwners
  return (
    <>
      {resources.length > 0 && (
        <ul>
          {resources.map(({ resourceType, resourceId, name }) => (
            <li key={resourceId}>
              <a href={navigation.resourceHref({ resourceTypeId: resourceType, resourceId })}>
                {name}
              </a>
            </li>
          ))}
        </ul>
      )}
      {hidden > 0 && (
        <p>
          {resources.length > 0 && 'and '}
          {hidden} {hidden === 1 ? 'resource' : 'resources'} in groups you cannot see.
        </p>
      )}
    </>
  )
}

export function PostgresDeletionDialog({
  cluster,
  scopeKey,
  onClose,
  onDeleted,
  onOutdated,
}: {
  cluster: PostgresCluster
  scopeKey: string
  onClose: () => void
  onDeleted: () => Promise<void>
  onOutdated: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const connections = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'deletion', cluster.id],
    resourceGroupId: cluster.resourceGroupId,
    load: (signal) =>
      fetchPostgresClusterDeletion(
        api.baseUrl,
        cluster.name,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const mutation = useScopedMutation(scopeKey)
  // The user confirms the list on the screen, so an older list must not be confirmed while a new one loads.
  const confirmed = connections.status === 'success' ? connections.resource : null
  return (
    <ConfirmationDialog
      title={`Delete ${cluster.name}?`}
      confirmLabel="Delete database"
      busy={mutation.busy}
      confirmDisabled={!confirmed}
      onCancel={onClose}
      onConfirm={() => {
        if (!confirmed) return
        void mutation
          .run(
            (signal) =>
              deletePostgresCluster(
                api.baseUrl,
                cluster,
                confirmed.confirmation,
                origin.credential(),
                api.tenantId,
                signal,
              ),
            async () => {
              onClose()
              await onDeleted()
            },
          )
          .catch(async (failure: unknown) => {
            if (!(failure instanceof ApiError)) return
            // The database or its connections changed: show the current state before the user confirms again.
            if (failure.status === 412) await onOutdated()
            if (failure.code === 'postgres.connections-not-confirmed') await connections.refresh()
          })
      }}
    >
      {cluster.lifecycle === 'Prepared' ? (
        <p>This database never ran. It is removed at once and cannot be restored.</p>
      ) : (
        <p>
          PostgreSQL stops, and applications lose access. Its data is kept until the scheduled
          deletion time, and the database can be restored until then.
        </p>
      )}
      <DeletionConnectionsState
        connections={connections}
        restorable={cluster.lifecycle !== 'Prepared'}
      />
      {mutation.error instanceof Error && (
        <Notice tone="error">
          {mutation.error.message}
          {mutation.error instanceof ApiError && <Owners problem={mutation.error.problem} />}
        </Notice>
      )}
    </ConfirmationDialog>
  )
}
