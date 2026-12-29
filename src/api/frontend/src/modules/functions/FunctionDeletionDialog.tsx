// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api/transport'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog } from '../../ui/components'
import { DeletionConnectionsState } from '../../ui/DeletionConnections'
import { deleteFunction, fetchFunctionDeletion } from './api'
import { deletionRefusal } from './model'
import type { FunctionApp } from './types'

export function FunctionDeletionDialog({
  app,
  scopeKey,
  onClose,
  onDeleted,
  onRefused,
}: {
  app: FunctionApp
  scopeKey: string
  onClose: () => void
  onDeleted: () => Promise<void>
  /** Reads the function again. */
  onRefused: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const connections = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'deletion', app.id],
    resourceGroupId: app.resourceGroupId,
    load: (signal) =>
      fetchFunctionDeletion(api.baseUrl, app.name, credential(), api.tenantId, signal),
  })
  const mutation = useScopedMutation(scopeKey)
  // The user confirms the list on the screen, so an older list must not be confirmed while a new one loads.
  const confirmed = connections.status === 'success' ? connections.resource : null
  return (
    <ConfirmationDialog
      title={`Delete ${app.name}?`}
      confirmLabel="Delete function"
      busy={mutation.busy}
      confirmDisabled={!confirmed}
      failure={deletionRefusal(mutation.error)}
      onCancel={onClose}
      onConfirm={() => {
        if (!confirmed) return
        void mutation
          .run(
            (signal) =>
              deleteFunction(
                api.baseUrl,
                app,
                confirmed.confirmation,
                credential(),
                api.tenantId,
                signal,
              ),
            async () => {
              onClose()
              await onDeleted()
            },
          )
          .catch((failure: unknown) =>
            // The user confirms again what is there now.
            Promise.all([
              onRefused(),
              failure instanceof ApiError &&
                failure.code === 'function-apps.connections-not-confirmed' &&
                connections.refresh(),
            ]),
          )
      }}
    >
      <p>
        Its calls and timers stop at once. vPole removes its releases, runs and counts. Databases
        and secrets that it uses stay.
      </p>
      <DeletionConnectionsState connections={connections} />
    </ConfirmationDialog>
  )
}
