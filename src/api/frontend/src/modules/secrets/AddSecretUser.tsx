// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { bindSecret, fetchResourceDeploymentSet, SecretApiError } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { isResourceName, resourceNameRule } from '../../data/resourceName'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { SecretMetadata } from '../../types'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import type { SecretUser } from './delivery'
import { accessNameOf, bindingKeyMappings, consumerKinds, runsInScope } from './model'
import { useSecretQuery, useSecretScope } from './queries'
import type { GroupResources } from './useSecretDeliveries'

/** Lets one more resource of the group read the Secret. */
export function AddSecretUser({
  secret,
  resources,
  users,
  onCancel,
  onSaved,
}: {
  secret: SecretMetadata
  resources: GroupResources
  /** Resources that already use it; each can be added once. */
  users: readonly SecretUser[]
  onCancel: () => void
  onSaved: () => Promise<void>
}) {
  const { api, resourceTypes } = useAppServices()
  const origin = useSecretScope(secret.resourceGroupId)
  const [selected, setSelected] = useState('')
  /** Null until the person changes the proposed name. */
  const [ownName, setOwnName] = useState<string | null>(null)
  const [mapping, setMapping] = useState(false)
  const [aliases, setAliases] = useState<Record<string, string>>({})
  const [moreOpen, setMoreOpen] = useState(false)
  const [validation, setValidation] = useState('')
  const choices = (resources.resource ?? []).filter(
    (item) =>
      Object.hasOwn(consumerKinds, item.resourceTypeId) &&
      !users.some(
        ({ binding }) =>
          binding.consumerType === item.resourceTypeId && binding.consumerId === item.resourceId,
      ),
  )
  const consumer = choices.find((item) => item.registrationId === selected)
  const placements = useSecretQuery(
    ['secrets', 'binding-placements', secret.id, consumer?.resourceTypeId, consumer?.resourceId],
    (token, signal) =>
      consumer
        ? fetchResourceDeploymentSet(
            api.baseUrl,
            consumer.resourceTypeId,
            consumer.resourceId,
            token,
            api.tenantId,
            signal,
          )
        : Promise.resolve([]),
    { enabled: Boolean(consumer), interval: 60000 },
  )
  const eligible =
    hasHealthyCurrentQueryData(resources) &&
    hasHealthyCurrentQueryData(placements) &&
    runsInScope(placements.resource ?? [], secret.isolationScopeId)
  const accessName = ownName ?? (consumer ? accessNameOf(consumer.displayName, secret.name) : '')
  const mutation = useScopedMutation(`${origin.writeIdentity}:${secret.id}:add`)
  const nameTaken =
    mutation.error instanceof SecretApiError && mutation.error.code === 'secrets.binding-name-taken'
  const [shownError, setShownError] = useState<unknown>(null)
  if (mutation.error !== shownError) {
    setShownError(mutation.error)
    if (nameTaken) setMoreOpen(true)
  }
  const nameInvalid = Boolean(consumer) && !isResourceName(accessName)
  return (
    <form
      className="panel"
      aria-label="Add resource"
      onSubmit={(event) => {
        event.preventDefault()
        if (mutation.busy) return
        const keyMappings = bindingKeyMappings(aliases, mapping)
        const names = Object.values(keyMappings)
        if (!consumer || !eligible) {
          setValidation('Select a resource that is deployed in the isolation scope of this secret.')
          return
        }
        if (nameInvalid) {
          setMoreOpen(true)
          setValidation('Correct the name of the access.')
          return
        }
        if (
          mapping &&
          (!names.length ||
            names.some((name) => !/^[A-Za-z0-9_.-]{1,128}$/.test(name)) ||
            new Set(names).size !== names.length)
        ) {
          setMoreOpen(true)
          setValidation(
            'Name at least one key. Each name must be different and use letters, digits, underscores, periods or hyphens.',
          )
          return
        }
        setValidation('')
        void mutation
          .run(
            (signal) =>
              bindSecret(
                api.baseUrl,
                secret.name,
                {
                  name: accessName,
                  consumer: {
                    kind: consumerKinds[consumer.resourceTypeId],
                    name: consumer.displayName,
                  },
                  keyMappings,
                },
                origin.credential(),
                api.tenantId,
                signal,
              ),
            onSaved,
          )
          .catch(() => {})
      }}
    >
      <h2 className="panel__title">Add resource</h2>
      <RequiredFieldsNote />
      <fieldset className="plain-fieldset ui-stack" disabled={mutation.busy}>
        <Field
          label="Resource"
          hint="A resource of the same group and isolation scope. A web service also needs a reference to the key in its configuration."
          note={
            consumer &&
            !eligible &&
            !placements.error && (
              <span className="field-missing">
                {hasHealthyCurrentQueryData(placements)
                  ? 'This resource has no deployment, or it runs in another isolation scope.'
                  : 'Checking its deployments…'}
              </span>
            )
          }
        >
          <select
            className="field__control"
            required
            value={selected}
            onChange={(event) => {
              setSelected(event.target.value)
              mutation.clearError()
              setValidation('')
            }}
          >
            <option value="">
              {resources.resource
                ? choices.length
                  ? 'Select a resource'
                  : 'No other resource of this group can use it'
                : 'Loading resources…'}
            </option>
            {choices.map((item) => (
              <option key={item.registrationId} value={item.registrationId}>
                {item.displayName} ·{' '}
                {resourceTypes.find((type) => type.id === item.resourceTypeId)?.label ??
                  item.resourceTypeId}
              </option>
            ))}
          </select>
        </Field>
        <details className="plain-disclosure" open={moreOpen}>
          <summary
            onClick={(event) => {
              event.preventDefault()
              setMoreOpen(!moreOpen)
            }}
          >
            More settings
          </summary>
          <div className="ui-stack">
            {consumer && (
              <Field label="Name of the access" hint={resourceNameRule} required>
                <input
                  className="field__control"
                  autoComplete="off"
                  spellCheck={false}
                  value={accessName}
                  aria-invalid={nameInvalid || nameTaken}
                  onChange={(event) => {
                    mutation.clearError()
                    setValidation('')
                    setOwnName(event.target.value)
                  }}
                />
                {nameTaken && (
                  <span className="field-error">
                    Another access has this name. Enter another one.
                  </span>
                )}
              </Field>
            )}
            <Field label="Keys">
              <select
                className="field__control"
                value={mapping ? 'mapped' : 'all'}
                onChange={(event) => setMapping(event.target.value === 'mapped')}
              >
                <option value="all">All keys with their names</option>
                <option value="mapped">Select and rename keys</option>
              </select>
            </Field>
            {mapping &&
              secret.keyNames.map((key) => (
                <Field
                  key={key}
                  label={`Name of ${key} in the resource`}
                  hint="Leave it empty to keep this key out."
                >
                  <input
                    className="field__control"
                    maxLength={128}
                    value={aliases[key] ?? ''}
                    onChange={(event) => setAliases({ ...aliases, [key]: event.target.value })}
                  />
                </Field>
              ))}
          </div>
        </details>
        {!moreOpen && (
          <p className="field__hint">
            {consumer && `The access is called ${accessName}. `}
            {mapping ? 'Selected keys' : 'All keys with their names'}.
          </p>
        )}
      </fieldset>
      {validation && <Notice tone="error">{validation}</Notice>}
      {!nameTaken && mutation.error instanceof Error && (
        <Notice tone="error">{mutation.error.message}</Notice>
      )}
      {resources.error && (
        <Notice tone="error">
          The resources of this group could not be loaded.{' '}
          <Button onClick={() => void resources.refresh()}>Try again</Button>
        </Notice>
      )}
      {placements.error && (
        <Notice tone="error">
          The deployments of this resource could not be loaded.{' '}
          <Button onClick={() => void placements.refresh()}>Try again</Button>
        </Notice>
      )}
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!eligible || mutation.busy}>
          Give access
        </Button>
        <Button disabled={mutation.busy} onClick={onCancel}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
