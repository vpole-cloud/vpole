// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { rotatePostgresPassword, validationMessage } from '../../api'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { PostgresCluster } from '../../types'
import { Button, ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { CredentialFacts, CredentialsButton, CredentialsNote } from './CredentialValues'
import { useRevealedCredentials } from './useRevealedCredentials'

// Mounted only in the active credential section. Revealing needs `pole/postgres.credentials.read`
// and rotating `pole/postgres.credentials.rotate`. Values never leave memory.
export function PostgresCredentials({
  cluster,
  canReveal,
  canRotate,
  onDirtyChange,
  onChanged,
}: {
  cluster: PostgresCluster
  canReveal: boolean
  canRotate: boolean
  onDirtyChange: (dirty: boolean) => void
  onChanged: () => Promise<void>
}) {
  const { api, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const scopeKey = `${origin.identity}:${cluster.id}`
  const credentials = useRevealedCredentials(cluster)
  const rotate = useScopedMutation(scopeKey)
  const failure =
    validationMessage(rotate.error, 'Password') ||
    (rotate.error instanceof Error ? rotate.error.message : null)
  const [password, setPassword] = useState('')
  const [confirming, setConfirming] = useState(false)
  useUnsavedChanges(Boolean(password), `${cluster.name} password`)
  useEffect(() => {
    onDirtyChange(Boolean(password))
    return () => onDirtyChange(false)
  }, [password, onDirtyChange])
  useEffect(() => {
    const hide = () => {
      setPassword('')
      setConfirming(false)
    }
    const hidden = () => {
      if (document.visibilityState === 'hidden') hide()
    }
    window.addEventListener('blur', hide)
    document.addEventListener('visibilitychange', hidden)
    return () => {
      window.removeEventListener('blur', hide)
      document.removeEventListener('visibilitychange', hidden)
    }
  }, [])
  return (
    <section className="panel">
      <div className="panel__header">
        <h2 className="panel__title">Database credentials</h2>
        {canReveal && <CredentialsButton credentials={credentials} disabled={rotate.busy} />}
      </div>
      {canReveal ? (
        <>
          {credentials.values && (
            <dl className="web-service-facts copy-facts">
              <CredentialFacts credentials={credentials} />
            </dl>
          )}
          <CredentialsNote credentials={credentials} cluster={cluster} />
        </>
      ) : (
        <p className="field__hint">Your access does not include reading the credentials.</p>
      )}
      {canRotate && (
        <form
          className="database-form"
          onSubmit={(event) => {
            event.preventDefault()
            if (!password || rotate.busy || credentials.busy) return
            rotate.clearError()
            setConfirming(true)
          }}
        >
          <div>
            <h3>Rotate password</h3>
            <p className="field__hint">
              The new password replaces the current one when the change is deployed. Applications
              that use the current password need the new one.
            </p>
          </div>
          <RequiredFieldsNote />
          <Field label="New database password">
            <input
              className="field__control"
              type="password"
              autoComplete="new-password"
              required
              value={password}
              onChange={(event) => setPassword(event.target.value)}
              disabled={rotate.busy}
            />
          </Field>
          <Button type="submit" disabled={!password || rotate.busy || credentials.busy}>
            Rotate password
          </Button>
          {!confirming && failure && <Notice tone="error">{failure}</Notice>}
        </form>
      )}
      {confirming && canRotate && (
        <ConfirmationDialog
          title={`Rotate password for ${cluster.name}?`}
          confirmLabel="Rotate password"
          busy={rotate.busy}
          failure={failure}
          onCancel={() => {
            rotate.clearError()
            setConfirming(false)
          }}
          onConfirm={() => {
            if (!password) return
            credentials.hide()
            void rotate
              .run(
                (signal) =>
                  rotatePostgresPassword(
                    api.baseUrl,
                    cluster.id,
                    password,
                    origin.credential(),
                    api.tenantId,
                    signal,
                  ),
                async () => {
                  setPassword('')
                  setConfirming(false)
                  await onChanged()
                  if (!origin.isCurrent()) return
                  notifications.publish(
                    'Password rotation accepted. The new password works when the change is deployed.',
                  )
                },
              )
              .catch(() => {})
          }}
        >
          Connected applications may need the new credentials before they can reconnect.
        </ConfirmationDialog>
      )}
    </section>
  )
}
