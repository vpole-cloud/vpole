// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { deleteResourceConnection } from '../../api'
import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, Notice } from '../../ui/components'
import type { ResourceConnection } from './connectionTypes'
import { useWebServiceMutation } from './useWebServiceMutation'

/**
 * Deletes the connection as the list shows it. When it changed in the meantime, the list is loaded again, and the user
 * can confirm only the version that this brings.
 */
export function DisconnectDialog({
  connection,
  allowed,
  onClose,
  onDeleted,
  listError,
  onReload,
}: {
  connection: ResourceConnection
  allowed: boolean
  onClose: () => void
  onDeleted: () => Promise<void>
  /** Why the list could not be loaded, or null. */
  listError: string | null
  onReload: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const mutation = useWebServiceMutation(`disconnect:${connection.id}`, allowed)
  const outdated = mutation.error instanceof ApiError && mutation.error.status === 412
  const [refusedGeneration, setRefusedGeneration] = useState<number | null>(null)
  const stale = refusedGeneration === connection.generation
  const [reloading, setReloading] = useState(false)
  const reload = async () => {
    setReloading(true)
    await onReload()
    setReloading(false)
  }
  return (
    <ConfirmationDialog
      title="Disconnect network access?"
      confirmLabel="Disconnect network"
      busy={mutation.busy}
      confirmDisabled={stale || reloading}
      onCancel={onClose}
      onConfirm={() => {
        void mutation
          .run(
            (signal) =>
              deleteResourceConnection(api.baseUrl, connection, credential(), api.tenantId, signal),
            async () => {
              onClose()
              await onDeleted()
            },
          )
          .catch(async (failure: unknown) => {
            if (!(failure instanceof ApiError) || failure.status !== 412) return
            setRefusedGeneration(connection.generation)
            await reload()
          })
      }}
    >
      <p>
        This deletes the connection declaration and requests cleanup of its network policies. The
        database, Secret bindings and saved application configuration remain. Connection references
        become unavailable; update application configuration separately.
      </p>
      {stale ? (
        <Notice tone="error">
          <p>
            {connection.name} changed after you opened it.{' '}
            {reloading
              ? 'Loading its current state…'
              : `Unable to load its current state. ${listError ?? ''}`}
          </p>
          {!reloading && <Button onClick={() => void reload()}>Retry connections</Button>}
        </Notice>
      ) : outdated ? (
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
