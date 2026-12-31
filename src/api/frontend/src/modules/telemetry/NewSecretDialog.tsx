// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useId, useRef, useState } from 'react'
import { createSecret, fetchIsolationScopes } from '../../api'
import { eligibilityKeys } from '../../data/queryKeys'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice } from '../../ui/components'
import { useModalDialog } from '../../ui/useModalDialog'
import { useSecretQuery, useSecretScope } from '../secrets/queries'
import { SecretValueFields } from '../secrets/SecretValueFields'
import {
  savedValues,
  useClearOnLeave,
  useWriteOnlyValues,
  validateValues,
  type ClearReason,
} from '../secrets/useWriteOnlyValues'
import type { SecretChoice } from './useSecretChoices'

const usualKey = ['authorization']

/**
 * Creates a secret for a header without leaving the form of the destination. Open it only for a reader who
 * may write secrets in the group, and outside of that form, because it has one of its own.
 */
export function NewSecretDialog({
  group,
  isolationScopeId,
  onCreated,
  onClose,
}: {
  group: { id: string; name: string }
  isolationScopeId: string
  onCreated: (secret: SecretChoice) => void
  onClose: () => void
}) {
  const { api } = useAppServices()
  const origin = useSecretScope(group.id)
  const dialog = useRef<HTMLDialogElement>(null)
  const first = useRef<HTMLInputElement>(null)
  const titleId = useId()
  const scopes = useSecretQuery(
    eligibilityKeys.scopes(group.id),
    (token, signal) => fetchIsolationScopes(api.baseUrl, group.id, token, api.tenantId, signal),
    { resourceGroupId: group.id },
  )
  const scope = scopes.resource?.find((item) => item.id === isolationScopeId)?.name
  const [name, setName] = useState('')
  const [problem, setProblem] = useState('')
  const values = useWriteOnlyValues(usualKey)
  const mutation = useScopedMutation(origin.writeIdentity)
  const { clear } = values
  const { cancel } = mutation
  const forget = useCallback(
    (reason: ClearReason) => {
      clear(reason)
      // A request that is being sent finishes while the person is away; canceled, its result is unknown.
      if (reason === 'left') cancel()
    },
    [clear, cancel],
  )
  // Back can hide the section with this dialog. A request that is being sent then finishes, because canceled, its
  // result is unknown: its secret still gets into the draft, and a refusal is shown when the section is back.
  const onHidden = () => {
    clear('left')
    if (!mutation.busy) onClose()
  }
  useModalDialog(dialog, onHidden, first)
  const stillEntered = useClearOnLeave(forget, values.filled)
  useUnsavedChanges(Boolean(name || values.filled), 'New secret')
  const [{ key, value }] = values.rows
  return (
    <dialog
      className="ui-dialog"
      ref={dialog}
      aria-labelledby={titleId}
      onCancel={(event) => {
        event.preventDefault()
        if (!mutation.busy) onClose()
      }}
    >
      <form
        className="telemetry-secret"
        onSubmit={(event) => {
          event.preventDefault()
          if (mutation.busy || !scope || !stillEntered()) return
          const wrong = !isResourceName(name)
            ? `Name: ${resourceNameRule}`
            : !value
              ? 'Enter the value.'
              : validateValues(values.rows)
          setProblem(wrong)
          if (wrong) return
          void mutation
            .run(
              (signal) =>
                createSecret(
                  api.baseUrl,
                  {
                    name,
                    purpose: 'Header of a telemetry destination',
                    resourceGroup: group.name,
                    isolationScope: scope,
                    values: savedValues(values.rows),
                  },
                  origin.credential(),
                  api.tenantId,
                  signal,
                ),
              ({ id }) => {
                onCreated({ id, name, keyNames: [key] })
                void origin.invalidate([
                  ['secrets'],
                  ['resource-groups'],
                  ['overview'],
                  ['search'],
                  ['audit-records'],
                ])
              },
            )
            .catch(() => {})
        }}
      >
        <h2 id={titleId}>New secret</h2>
        <p>In {group.name}. vPole encrypts the value, and nobody can read it back here.</p>
        <fieldset disabled={mutation.busy}>
          <Field label="Name">
            <input
              className="field__control"
              ref={first}
              required
              autoComplete="off"
              spellCheck={false}
              maxLength={resourceNameMaximumLength}
              pattern={resourceNamePattern}
              title={resourceNameRule}
              value={name}
              onChange={(event) => setName(event.target.value)}
            />
          </Field>
          <SecretValueFields
            single
            rows={values.rows}
            onChange={values.setRows}
            cleared={values.cleared}
            valueHint="The whole header value, for example with Bearer. It is cleared when you are away for five minutes."
          />
        </fieldset>
        {scopes.failure && (
          <Notice tone="error">
            {scopes.failure} <Button onClick={() => void scopes.refresh()}>Try again</Button>
          </Notice>
        )}
        {scopes.resource && !scope && (
          <Notice tone="error">
            The isolation scope of the destination was not found, so it cannot get a new secret.
          </Notice>
        )}
        {problem && <Notice tone="error">{problem}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <div className="ui-dialog__actions">
          <Button disabled={mutation.busy} onClick={onClose}>
            Cancel
          </Button>
          <Button variant="primary" type="submit" disabled={mutation.busy || !scope}>
            {mutation.busy
              ? 'Creating…'
              : !scopes.resource && !scopes.failure
                ? 'Loading…'
                : 'Create secret'}
          </Button>
        </div>
      </form>
    </dialog>
  )
}
