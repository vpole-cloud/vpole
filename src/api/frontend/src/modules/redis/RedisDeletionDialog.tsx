// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError, deleteRedisService, fetchRedisServiceDeletion } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { RedisService } from '../../types'
import { Button, ConfirmationDialog, Notice } from '../../ui/components'
import { DeletionConnections } from '../../ui/DeletionConnections'

export function RedisDeletionDialog({
  redis,
  scopeKey,
  onClose,
  onDeleted,
  onOutdated,
}: {
  redis: RedisService
  scopeKey: string
  onClose: () => void
  onDeleted: () => Promise<void>
  onOutdated: () => Promise<unknown>
}) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const connections = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['redis', 'deletion', redis.id],
    resourceGroupId: redis.resourceGroupId,
    load: (signal) =>
      fetchRedisServiceDeletion(api.baseUrl, redis.name, origin.credential(), api.tenantId, signal),
  })
  const mutation = useScopedMutation(scopeKey)
  // The user confirms the list on the screen, so an older list must not be confirmed while a new one loads.
  const confirmed = connections.status === 'success' ? connections.resource : null
  return (
    <ConfirmationDialog
      title={`Delete ${redis.name}?`}
      confirmLabel="Delete Redis"
      busy={mutation.busy}
      confirmDisabled={!confirmed}
      onCancel={onClose}
      onConfirm={() => {
        if (!confirmed) return
        void mutation
          .run(
            (signal) =>
              deleteRedisService(
                api.baseUrl,
                redis,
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
            // The service or its connections changed: show the current state before the user confirms again.
            if (failure.status === 412) await onOutdated()
            if (failure.code === 'redis-services.connections-not-confirmed')
              await connections.refresh()
          })
      }}
    >
      <p>
        This removes the Redis workload and its storage. Applications using it will lose access.
      </p>
      {confirmed ? (
        <DeletionConnections connections={confirmed} />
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
