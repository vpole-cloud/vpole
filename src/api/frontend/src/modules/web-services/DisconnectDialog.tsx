// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { deleteResourceConnection } from '../../api'
import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Notice } from '../../ui/components'
import type { ResourceConnection } from './connectionTypes'
import { useWebServiceMutation } from './useWebServiceMutation'

/**
 * Deletes the connection as the list shows it. When it changed in the meantime, the list is loaded again, and the user
 * confirms the current version.
 */
export function DisconnectDialog({
  connection,
  allowed,
  onClose,
  onDeleted,
  onOutdated,
}: {
  connection: ResourceConnection
  allowed: boolean
  onClose: () => void
  onDeleted: (guard: () => void) => Promise<void>
  onOutdated: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const mutation = useWebServiceMutation(`disconnect:${connection.id}`, allowed)
  const outdated = mutation.error instanceof ApiError && mutation.error.status === 412
  return (
    <ConfirmationDialog
      title="Disconnect network access?"
      confirmLabel="Disconnect network"
      busy={mutation.busy}
      onCancel={onClose}
      onConfirm={() => {
        void mutation
          .run(
            (signal) =>
              deleteResourceConnection(api.baseUrl, connection, credential(), api.tenantId, signal),
            async (_value, guard) => {
              onClose()
              await onDeleted(guard)
            },
          )
          .catch(async (failure: unknown) => {
            if (failure instanceof ApiError && failure.status === 412) await onOutdated()
          })
      }}
    >
      <p>
        This deletes the connection declaration and requests policy cleanup on its targets. The
        database, Secret bindings and saved application configuration remain. Connection references
        become unavailable; update application configuration separately.
      </p>
      {outdated ? (
        <Notice tone="error">
          {connection.name} changed after you opened it. Its current state is loaded; confirm again
          to delete it.
        </Notice>
      ) : (
        mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>
      )}
    </ConfirmationDialog>
  )
}
