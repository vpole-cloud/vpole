// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useState } from 'react'
import { rotateSecret, SecretApiError } from '../../api'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { SecretMetadata } from '../../types'
import { Button, ConfirmationDialog, Notice, RequiredFieldsNote } from '../../ui/components'
import { useSecretScope } from './queries'
import { SecretKeys } from './SecretOverview'
import { SecretValueFields } from './SecretValueFields'
import { useClearOnLeave, useWriteOnlyValues, validateValues } from './useWriteOnlyValues'

export function SecretValues({
  secret,
  active,
  canReplace,
  onDirtyChange,
  onRefresh,
  onSaved,
}: {
  secret: SecretMetadata
  /** Whether the section is shown; entered values are forgotten when it is not. */
  active: boolean
  canReplace: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => Promise<SecretMetadata | null>
  onSaved: () => Promise<void>
}) {
  return (
    <div className="ui-stack">
      <section className="panel" aria-label="Keys">
        <div className="panel__header">
          <h2 className="panel__title">Keys</h2>
        </div>
        <SecretKeys secret={secret} />
        {!canReplace && !secret.managedBy && (
          <p>Your access lets you view this secret, but not change its values.</p>
        )}
      </section>
      {canReplace && (
        <ReplaceValues
          secret={secret}
          active={active}
          onDirtyChange={onDirtyChange}
          onRefresh={onRefresh}
          onSaved={onSaved}
        />
      )}
    </div>
  )
}

function ReplaceValues({
  secret,
  active,
  onDirtyChange,
  onRefresh,
  onSaved,
}: Omit<Parameters<typeof SecretValues>[0], 'canReplace'>) {
  const { api, notifications } = useAppServices()
  const origin = useSecretScope(secret.resourceGroupId)
  const values = useWriteOnlyValues(secret.keyNames)
  /** The version whose keys the form started from. */
  const [base, setBase] = useState({ version: secret.currentVersion, keys: secret.keyNames })
  const [validation, setValidation] = useState('')
  const [confirming, setConfirming] = useState(false)
  const mutation = useScopedMutation(`${origin.writeIdentity}:${secret.id}`)
  const { cancel } = mutation
  const leave = useCallback(() => {
    cancel()
    setConfirming(false)
  }, [cancel])
  useClearOnLeave(values.clear, leave, active)
  const dirty =
    values.rows.some((row) => row.confirmed) ||
    JSON.stringify(values.rows.map((row) => row.key)) !==
      JSON.stringify(base.keys.length ? base.keys : [''])
  useUnsavedChanges(dirty, secret.name)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [onDirtyChange, dirty])
  // Git can also change the keys without a new version of the values.
  const changed =
    base.version !== secret.currentVersion || base.keys.join() !== secret.keyNames.join()
  // An untouched form follows the secret; a draft waits for its author.
  if (changed && !dirty && !mutation.busy) {
    setBase({ version: secret.currentVersion, keys: secret.keyNames })
    values.restart(secret.keyNames)
  }
  const refused =
    mutation.error instanceof SecretApiError && mutation.error.code === 'secrets.version-conflict'
  // Only a draft can be in conflict; after an accepted replacement the form is empty again.
  const conflict = dirty && (changed || refused)
  const missing = Boolean(secret.missingValueKeys?.length)
  const someStored = (secret.missingValueKeys?.length ?? 0) < secret.keyNames.length
  // The keys of a secret from Git are declared there, and the API refuses any other set.
  const fixedKeys = Boolean(secret.gitOps)
  return (
    <section className="panel" aria-label="New values">
      <h2 className="panel__title">
        {missing ? 'Supply the missing values' : 'Replace all values'}
      </h2>
      <p>
        {!someStored
          ? 'Enter a value for every key.'
          : missing
            ? 'Enter every key, also those that have a value: vPole replaces all of them together.'
            : fixedKeys
              ? 'Enter every value again. vPole cannot show stored values.'
              : 'Enter every key again. vPole cannot show stored values, and a key that you leave out is removed.'}{' '}
        {fixedKeys && 'The keys are declared in Git. Change them there. '}
        The values are cleared when you leave this section or switch to another window.
      </p>
      {conflict && (
        <Notice tone="error">
          The secret was changed after you opened this form. Your entries are still here. Load the
          current version and check every key before you send them.{' '}
          <Button
            onClick={() =>
              void onRefresh().then((latest) => {
                if (!latest || !origin.isCurrent()) return
                setBase({ version: latest.currentVersion, keys: latest.keyNames })
                if (fixedKeys)
                  values.setRows(
                    latest.keyNames.map(
                      (key) => values.rows.find((row) => row.key === key) ?? { key, value: '' },
                    ),
                  )
                mutation.clearError()
                setValidation(
                  `This is version ${latest.currentVersion} now, with the keys ${latest.keyNames.join(', ')}. Check every key before you send your values.`,
                )
              })
            }
          >
            Load the current version
          </Button>
        </Notice>
      )}
      <form
        onSubmit={(event) => {
          event.preventDefault()
          const error = validateValues(values.rows)
          setValidation(error)
          if (!error && !mutation.busy && !conflict) setConfirming(true)
        }}
      >
        <RequiredFieldsNote />
        <fieldset className="plain-fieldset" disabled={mutation.busy}>
          <SecretValueFields
            rows={values.rows}
            onChange={values.setRows}
            cleared={values.cleared}
            fixedKeys={fixedKeys}
          />
        </fieldset>
        {validation && <Notice tone="warning">{validation}</Notice>}
        {!refused && mutation.error instanceof Error && (
          <Notice tone="error">{mutation.error.message}</Notice>
        )}
        <div className="row-actions">
          <Button type="submit" variant="primary" disabled={mutation.busy || conflict}>
            {missing ? 'Supply values' : 'Replace values'}
          </Button>
        </div>
      </form>
      {confirming && (
        <ConfirmationDialog
          title={`Replace all values of ${secret.name}?`}
          confirmLabel="Replace values"
          busy={mutation.busy}
          onCancel={() => setConfirming(false)}
          onConfirm={() => {
            void mutation
              .run(
                (signal) =>
                  rotateSecret(
                    api.baseUrl,
                    secret.id,
                    base.version,
                    Object.fromEntries(values.rows.map((row) => [row.key, row.value])),
                    origin.credential(),
                    api.tenantId,
                    signal,
                  ),
                async (updated) => {
                  setConfirming(false)
                  setBase({ version: updated.currentVersion, keys: updated.keyNames })
                  values.restart(updated.keyNames)
                  await onSaved()
                  if (origin.isCurrent())
                    notifications.publish(`Version ${updated.currentVersion} was saved.`)
                },
              )
              .catch(() => {
                if (origin.isCurrent()) setConfirming(false)
              })
          }}
        >
          <p>
            The secret will have {values.rows.length} {values.rows.length === 1 ? 'key' : 'keys'}:{' '}
            {values.rows.map((row) => row.key).join(', ')}. The resources that use it get the new
            version. Web services restart by themselves when a value they read changes; other
            resources may need a restart.
          </p>
        </ConfirmationDialog>
      )}
    </section>
  )
}
