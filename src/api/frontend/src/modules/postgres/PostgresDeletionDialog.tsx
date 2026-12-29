// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, deletePostgresCluster, fetchPostgresClusterDeletion } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { DeletionConnectionsState } from '../../ui/DeletionConnections'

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
      <p>
        This removes the database workload and its storage. Applications using it will lose access.
      </p>
      <DeletionConnectionsState connections={connections} />
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
    </ConfirmationDialog>
  )
}
