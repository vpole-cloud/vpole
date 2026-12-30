// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Notice } from '../../ui/components'
import { DeletionConnectionsState } from '../../ui/DeletionConnections'
import { deleteWebService, fetchWebServiceDeletion } from './api'
import type { WebService } from './types'
import { useWebServiceMutation } from './useWebServiceMutation'

export function WebServiceDeletionDialog({
  service,
  onClose,
  onDeleted,
  onOutdated,
}: {
  service: WebService
  onClose: () => void
  onDeleted: () => Promise<unknown>
  onOutdated: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const { credential } = useApiScope(api)
  const connections = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['web-services', 'deletion', service.id],
    resourceGroupId: service.resourceGroupId,
    load: (signal) =>
      fetchWebServiceDeletion(api.baseUrl, service.name, credential(), api.tenantId, signal),
  })
  // The page shows the dialog only to somebody who may delete the service.
  const mutation = useWebServiceMutation(`delete:${service.id}`, true)
  // The user confirms the list on the screen, so an older list must not be confirmed while a new one loads.
  const confirmed = connections.status === 'success' ? connections.resource : null
  return (
    <ConfirmationDialog
      title={`Delete ${service.name}?`}
      confirmLabel="Delete service"
      busy={mutation.busy}
      confirmDisabled={!confirmed}
      onCancel={onClose}
      onConfirm={() => {
        if (!confirmed) return
        void mutation
          .run(
            (signal) =>
              deleteWebService(
                api.baseUrl,
                service,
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
          .catch(async (failure: unknown) => {
            if (!(failure instanceof ApiError)) return
            // The service or its connections changed: show the current state before the user confirms again.
            if (failure.status === 412) await onOutdated()
            if (failure.code === 'web-services.connections-not-confirmed')
              await connections.refresh()
          })
      }}
    >
      <p>
        This removes the service, its addresses and its instances. Databases and other resources
        that it uses stay.
      </p>
      <DeletionConnectionsState connections={connections} />
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
    </ConfirmationDialog>
  )
}
