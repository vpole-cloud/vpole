// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { deleteSecret } from '../../api'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { catalogId } from '../../shell/workspaceState'
import type { SecretMetadata } from '../../types'
import { ConfirmationDialog, Notice } from '../../ui/components'
import type { SecretUser } from './delivery'
import { secretType } from './pages'
import { useSecretScope } from './queries'
import { listUsers, userIdentity } from './userIdentity'
import type { GroupResources } from './useSecretDeliveries'

export function SecretDeletionDialog({
  secret,
  users,
  resources,
  onClose,
}: {
  secret: SecretMetadata
  /** Null while it is not known who uses the secret; the API then decides alone. */
  users: readonly SecretUser[] | null
  resources: GroupResources
  onClose: () => void
}) {
  const { api, navigation, notifications, resourceTypes } = useAppServices()
  const origin = useSecretScope(secret.resourceGroupId)
  const mutation = useScopedMutation(`${origin.writeIdentity}:${secret.id}:delete`)
  const used = Boolean(users?.length)
  return (
    <ConfirmationDialog
      title={`Delete ${secret.name}?`}
      confirmLabel="Delete secret"
      busy={mutation.busy}
      confirmDisabled={used}
      onCancel={onClose}
      onConfirm={() =>
        void mutation
          .run(
            (signal) =>
              deleteSecret(api.baseUrl, secret.id, origin.credential(), api.tenantId, signal),
            async () => {
              navigation.openResource(
                { resourceTypeId: secretType, resourceId: catalogId },
                { replace: true },
              )
              // Opening a page removes an earlier message.
              notifications.publish(`${secret.name} was deleted.`)
              await origin.invalidate([
                ['secrets'],
                ['resource-groups'],
                ['overview'],
                ['search'],
                ['audit-records'],
              ])
            },
          )
          // A resource may have been added after the dialog opened; the refusal names the reason.
          .catch(() => void origin.invalidate([['secrets']]))
      }
    >
      {used ? (
        <p>
          {listUsers(users!.map((user) => userIdentity(user.binding, resources, resourceTypes)))}{' '}
          {users!.length === 1 ? 'uses' : 'use'} this secret. Remove{' '}
          {users!.length === 1 ? 'its' : 'their'} access first.
        </p>
      ) : (
        <p>This permanently deletes the secret with all versions of its values.</p>
      )}
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
    </ConfirmationDialog>
  )
}
