// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { bindSecret, fetchAvailableDeploymentTargets, fetchResourceDeploymentSet } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { eligibilityKeys } from '../../data/queryKeys'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { SecretMetadata } from '../../types'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { deploymentStatus } from '../operations/deploymentStatus'
import type { SecretUser } from './delivery'
import { bindingKeyMappings, liveBindingPlacements } from './model'
import { secretType } from './pages'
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
  const [all, setAll] = useState(true)
  const [deploymentIds, setDeploymentIds] = useState<string[]>([])
  const [mapping, setMapping] = useState(false)
  const [aliases, setAliases] = useState<Record<string, string>>({})
  const [moreOpen, setMoreOpen] = useState(false)
  const [validation, setValidation] = useState('')
  const choices = (resources.resource ?? []).filter(
    (item) =>
      item.resourceTypeId !== secretType &&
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
  const targets = useSecretQuery(
    eligibilityKeys.targets(consumer?.resourceTypeId, secret.isolationScopeId, false),
    (token, signal) =>
      consumer
        ? fetchAvailableDeploymentTargets(
            api.baseUrl,
            secret.isolationScopeId,
            token,
            api.tenantId,
            signal,
            false,
            consumer.resourceTypeId,
          )
        : Promise.resolve([]),
    { enabled: Boolean(consumer) && !all, resourceGroupId: secret.resourceGroupId },
  )
  const { live, eligible: matchesScope } = liveBindingPlacements(
    placements.resource ?? [],
    secret.isolationScopeId,
  )
  const eligible =
    hasHealthyCurrentQueryData(resources) && hasHealthyCurrentQueryData(placements) && matchesScope
  const mutation = useScopedMutation(`${origin.writeIdentity}:${secret.id}:add`)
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
        if (
          !all &&
          (!deploymentIds.length ||
            deploymentIds.some((id) => !live.some((item) => item.deploymentId === id)))
        ) {
          setMoreOpen(true)
          setValidation('Select at least one deployment.')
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
                secret.id,
                {
                  consumerType: consumer.resourceTypeId,
                  consumerId: consumer.resourceId,
                  allDeployments: all,
                  deploymentIds: all ? [] : deploymentIds,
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
              setDeploymentIds([])
              setValidation('')
            }}
          >
            <option value="">
              {resources.resource
                ? choices.length
                  ? 'Select a resource'
                  : 'No other resource in this group'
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
            <Field label="Deployments">
              <select
                className="field__control"
                value={all ? 'all' : 'selected'}
                onChange={(event) => setAll(event.target.value === 'all')}
              >
                <option value="all">All, also later ones</option>
                <option value="selected">Only selected ones</option>
              </select>
            </Field>
            {!all && eligible && (
              <fieldset className="plain-fieldset">
                <legend>Deployments that get the secret</legend>
                {live.map((item) => (
                  <label className="toggle-row" key={item.deploymentId}>
                    <input
                      type="checkbox"
                      checked={deploymentIds.includes(item.deploymentId)}
                      onChange={(event) =>
                        setDeploymentIds(
                          event.target.checked
                            ? [...deploymentIds, item.deploymentId]
                            : deploymentIds.filter((id) => id !== item.deploymentId),
                        )
                      }
                    />
                    {targets.resource?.find((target) => target.id === item.deploymentTargetId)
                      ?.displayName ?? item.deploymentTargetId}{' '}
                    · {deploymentStatus(item).label} · {item.deploymentId.slice(0, 8)}
                  </label>
                ))}
              </fieldset>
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
            {all && !mapping ? 'Defaults' : 'Settings'}:{' '}
            {all ? 'all deployments, also later ones' : 'selected deployments'},{' '}
            {mapping ? 'selected keys' : 'all keys with their names'}.
          </p>
        )}
      </fieldset>
      {validation && <Notice tone="error">{validation}</Notice>}
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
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
