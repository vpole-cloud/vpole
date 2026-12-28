// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, deleteSeaweedFS, fetchSeaweedFSDeletion } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, Notice } from '../../ui/components'
import { DeletionConnections } from '../../ui/DeletionConnections'
import type { SeaweedFSInstance } from './types'

export function SeaweedFSDeletionDialog({
  instance,
  scopeKey,
  onClose,
  onDeleted,
  onOutdated,
}: {
  instance: SeaweedFSInstance
  scopeKey: string
  onClose: () => void
  onDeleted: () => Promise<unknown>
  onOutdated: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const context = () => ({ ...api, token: origin.credential() })
  const connections = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'deletion', instance.id],
    resourceGroupId: instance.resourceGroupId,
    load: (signal) => fetchSeaweedFSDeletion(context(), instance.name, signal),
  })
  const mutation = useScopedMutation(scopeKey)
  // The user confirms the list on the screen, so an older list must not be confirmed while a new one loads.
  const confirmed = connections.status === 'success' ? connections.resource : null
  return (
    <ConfirmationDialog
      title={`Delete ${instance.name}?`}
      confirmLabel="Delete SeaweedFS"
      busy={mutation.busy}
      confirmDisabled={!confirmed}
      onCancel={onClose}
      onConfirm={() => {
        if (!confirmed) return
        void mutation
          .run(
            (signal) => deleteSeaweedFS(context(), instance, confirmed.confirmation, signal),
            async () => {
              onClose()
              await onDeleted()
            },
          )
          .catch(async (failure: unknown) => {
            if (!(failure instanceof ApiError)) return
            // The instance or its connections changed: show the current state before the user confirms again.
            if (failure.status === 412) await onOutdated()
            if (failure.code === 'seaweedfs.connections-not-confirmed') await connections.refresh()
          })
      }}
    >
      {instance.lifecycle === 'Prepared' ? (
        <p>This instance never ran. It is removed at once and cannot be restored.</p>
      ) : (
        <p>
          Access will close. The data is retained until the scheduled deletion time, and the
          instance can be restored until then.
        </p>
      )}
      {confirmed ? (
        <>
          <DeletionConnections connections={confirmed} />
          {confirmed.confirmation && instance.lifecycle !== 'Prepared' && (
            <p>A restore does not bring connections back.</p>
          )}
        </>
      ) : connections.status === 'error' ? (
        <Notice tone="error">
          <p>Unable to load its connections. {connections.error}</p>
          <Button onClick={() => void connections.refresh()}>Retry connections</Button>
        </Notice>
      ) : (
        <p>Loading its connections…</p>
      )}
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
    </ConfirmationDialog>
  )
}
