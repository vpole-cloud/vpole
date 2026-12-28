// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useEffect, useState } from 'react'
import { SecretApiError, supplySecretValues } from '../../api'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { SecretMetadata } from '../../types'
import { Button, ConfirmationDialog, Notice, RequiredFieldsNote } from '../../ui/components'
import { useSecretScope } from './queries'
import { SecretKeys } from './SecretOverview'
import { SecretValueFields } from './SecretValueFields'
import {
  useClearOnLeave,
  useWriteOnlyValues,
  validateValues,
  type ClearReason,
} from './useWriteOnlyValues'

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

const stateOf = ({ revision, currentVersion, keyNames }: SecretMetadata) => ({
  revision,
  version: currentVersion,
  keys: keyNames,
})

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
  /** The state of the secret that the entries were made for. */
  const [base, setBase] = useState(() => stateOf(secret))
  /** Whether the secret changed under a draft, but not in its keys or values. */
  const [followed, setFollowed] = useState(false)
  const [validation, setValidation] = useState('')
  const [confirming, setConfirming] = useState(false)
  const mutation = useScopedMutation(`${origin.writeIdentity}:${secret.id}`)
  const { clear } = values
  const { cancel } = mutation
  const forget = useCallback(
    (reason: ClearReason) => {
      clear(reason)
      setConfirming(false)
      // A request that is being sent finishes while the person is away; canceled, its result is unknown.
      if (reason === 'left') cancel()
    },
    [clear, cancel],
  )
  const stillEntered = useClearOnLeave(forget, values.filled, active)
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
    setBase(stateOf(secret))
    setFollowed(false)
    values.replaceKeys(secret.keyNames)
  }
  // Another user or purpose of the secret changes nothing that the entries depend on.
  if (!changed && base.revision < secret.revision && !mutation.busy) {
    setBase(stateOf(secret))
    setFollowed(dirty)
  }
  const outdated =
    mutation.error instanceof SecretApiError && mutation.error.code === 'secrets.version-changed'
  const refused = outdated && !followed
  // Only a draft can be in conflict; an accepted replacement or five minutes away leave no draft.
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
        You can switch to another window to copy values. They are cleared when you leave this
        section or stay away for 5 minutes.
      </p>
      {conflict && (
        <Notice tone="error">
          The secret was changed after you opened this form. Your entries are still here. Load the
          current version and check every key before you send them.{' '}
          <Button
            onClick={() =>
              void onRefresh().then((latest) => {
                if (!latest || !origin.isCurrent()) return
                setBase(stateOf(latest))
                setFollowed(false)
                if (fixedKeys) values.replaceKeys(latest.keyNames)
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
      {!conflict && followed && dirty && (
        <Notice>
          Something else about this secret was changed after you opened this form, for example who
          may use it. The stored values are the same, and your entries are still here. You can save
          them.
        </Notice>
      )}
      <form
        onSubmit={(event) => {
          event.preventDefault()
          if (!stillEntered()) return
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
        {!conflict && !(outdated && followed) && mutation.error instanceof Error && (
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
            if (!stillEntered()) return
            setFollowed(false)
            void mutation
              .run(
                (signal) =>
                  supplySecretValues(
                    api.baseUrl,
                    { id: secret.id, name: secret.name, revision: base.revision },
                    Object.fromEntries(values.rows.map((row) => [row.key, row.value])),
                    origin.credential(),
                    api.tenantId,
                    signal,
                  ),
                async ({ revision }) => {
                  const keys = values.rows.map((row) => row.key).sort()
                  // The server accepted the values for exactly this version, so they are the next one.
                  const version = base.version + 1
                  setConfirming(false)
                  setBase({ revision, version, keys })
                  values.restart(keys)
                  await onSaved()
                  if (origin.isCurrent()) notifications.publish(`Version ${version} was saved.`)
                },
              )
              .catch((failure: unknown) => {
                if (!origin.isCurrent()) return
                setConfirming(false)
                // The current state tells whether the values changed or only something else.
                if (failure instanceof SecretApiError && failure.status === 412) void onRefresh()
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
