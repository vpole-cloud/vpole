// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { removeSecretBinding } from '../../api'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { SecretMetadata } from '../../types'
import { Button, ConfirmationDialog, EmptyState, Notice } from '../../ui/components'
import { AddSecretUser } from './AddSecretUser'
import { userKeys, type SecretUser } from './delivery'
import { useSecretScope } from './queries'
import { SecretUserDelivery, SecretUserName } from './SecretUser'
import type { GroupResources, SecretDeliveries } from './useSecretDeliveries'
import { userIdentity } from './userIdentity'

/** The resources that may read the Secret, with what they get and whether they got it. */
export function SecretUsers({
  secret,
  deliveries,
  resources,
  canAdd,
  canRemove,
  onChanged,
}: {
  secret: SecretMetadata
  deliveries: SecretDeliveries
  resources: GroupResources
  /** `pole/secrets.write`, plus `pole/secrets.managed-bindings.write` for a credential of a resource. */
  canAdd: boolean
  /** `pole/secrets.write`. */
  canRemove: boolean
  onChanged: () => Promise<void>
}) {
  const { api, resourceTypes } = useAppServices()
  const origin = useSecretScope(secret.resourceGroupId)
  const mutation = useScopedMutation(`${origin.writeIdentity}:${secret.id}`)
  const [removing, setRemoving] = useState<SecretUser | null>(null)
  const [adding, setAdding] = useState(false)
  const { users } = deliveries
  const nameOf = (user: SecretUser) => {
    const identity = userIdentity(user.binding, resources, resourceTypes)
    return identity.kind === 'named' ? identity.name : `this ${identity.type}`
  }
  return (
    <>
      {adding && canAdd && (
        <AddSecretUser
          secret={secret}
          resources={resources}
          users={users ?? []}
          onCancel={() => setAdding(false)}
          onSaved={async () => {
            setAdding(false)
            await onChanged()
          }}
        />
      )}
      <section className="panel" aria-label="Used by">
        <div className="panel__header">
          <h2 className="panel__title">Used by</h2>
          {canAdd && !adding && (
            <Button variant="primary" onClick={() => setAdding(true)}>
              Add resource
            </Button>
          )}
        </div>
        <p>
          These resources may read this secret. vPole copies it to the cluster for them, and
          “Delivered” means that the copy has the current version. Web services restart by
          themselves when a value they read changes; other resources may need a restart.
        </p>
        {!users ? (
          <EmptyState
            title={
              deliveries.error ? 'It is not known who uses this secret.' : 'Loading resources…'
            }
          />
        ) : !users.length ? (
          <EmptyState title="No resource uses this secret yet." />
        ) : (
          <ul
            className="secret-users secret-users--managed"
            aria-label="Resources that use this secret"
          >
            {users.map((user) => (
              <li key={user.binding.id} data-testid={`secret-user-${user.binding.id}`}>
                <div>
                  <SecretUserName user={user} resources={resources} />
                </div>
                <div>
                  <SecretUserDelivery user={user} currentVersion={secret.currentVersion} />
                </div>
                <div>
                  {userKeys(user)}
                  {user.binding.name !== user.binding.id && (
                    <p className="field__hint">Access {user.binding.name}</p>
                  )}
                  {user.binding.usage === 'BackupStorage' && (
                    <p className="field__hint">For backup storage</p>
                  )}
                </div>
                {canRemove && (
                  <div>
                    {user.binding.gitOps ? (
                      'Managed by Git'
                    ) : user.binding.id === secret.managedBy?.bindingId ? (
                      'Owner of this secret'
                    ) : (
                      <Button
                        aria-label={`Remove access of ${nameOf(user)}`}
                        onClick={() => setRemoving(user)}
                      >
                        Remove access
                      </Button>
                    )}
                  </div>
                )}
              </li>
            ))}
          </ul>
        )}
      </section>
      {removing && canRemove && (
        <ConfirmationDialog
          title={`Remove access of ${nameOf(removing)}?`}
          confirmLabel="Remove access"
          busy={mutation.busy}
          onCancel={() => {
            mutation.clearError()
            setRemoving(null)
          }}
          onConfirm={() => {
            void mutation
              .run(
                (signal) =>
                  removeSecretBinding(
                    api.baseUrl,
                    secret,
                    removing.binding.name,
                    origin.credential(),
                    api.tenantId,
                    signal,
                  ),
                async () => {
                  setRemoving(null)
                  await onChanged()
                },
              )
              // Something else may have changed; the next press then uses the current version.
              .catch(() => void origin.invalidate([['secrets']]))
          }}
        >
          <p>
            vPole removes the copy from the cluster. If {nameOf(removing)} still needs this secret,
            change its configuration first. The secret and the resource stay.
          </p>
          {mutation.error instanceof Error && (
            <Notice tone="error">{mutation.error.message}</Notice>
          )}
        </ConfirmationDialog>
      )}
    </>
  )
}
