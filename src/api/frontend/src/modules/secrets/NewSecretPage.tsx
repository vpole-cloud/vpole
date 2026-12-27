// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCallback, useState } from 'react'
import { createSecret, fetchIsolationScopes } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { eligibilityKeys } from '../../data/queryKeys'
import { isBlocking, requirement, type Requirement } from '../../data/requirements'
import { useRequestedGroup } from '../../data/useRequestedGroup'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { GroupOptions } from '../../ui/GroupOptions'
import { MissingRequirements, RequirementNote, RequirementPlaceholder } from '../../ui/Requirement'
import { CreatePage } from '../../ui/ResourcePage'
import { secretList, secretType } from './pages'
import { secretPermissions } from './permissions'
import { useSecretQuery, useSecretScope } from './queries'
import { SecretValueFields } from './SecretValueFields'
import {
  useClearOnLeave,
  useWriteOnlyValues,
  validateValues,
  type ClearReason,
} from './useWriteOnlyValues'

export function NewSecretPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: secretList, href: navigation.href('secrets') }}
      title="New secret"
      description="vPole encrypts the values. Nobody can read them back here."
      permission={secretPermissions.write}
    >
      <NewSecretForm />
    </CreatePage>
  )
}

function NewSecretForm() {
  const { api, navigation, tenant } = useAppServices()
  const origin = useSecretScope()
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(api.tenantId),
    permits: (resourceGroupId) => tenant.can(secretPermissions.write, { resourceGroupId }),
  })
  const [name, setName] = useState('')
  const [purpose, setPurpose] = useState('')
  const [groupId, setGroupId] = useState('')
  const [scopeId, setScopeId] = useState('')
  const requestedGroup = useRequestedGroup()
  const group = groupId || requestedGroup || groups.items[0]?.id || ''
  const scopes = useSecretQuery(
    eligibilityKeys.scopes(group),
    (token, signal) => fetchIsolationScopes(api.baseUrl, group, token, api.tenantId, signal),
    { enabled: Boolean(group), resourceGroupId: group || undefined },
  )
  const activeScopes = (scopes.resource ?? []).filter((item) => item.lifecycle === 'active')
  const isolation = scopeId || activeScopes.find((item) => item.isDefault)?.id || ''
  const groupState = requirement(groups, groups.items, group)
  const isolationState: Requirement =
    groupState.kind === 'ready' && group
      ? requirement(scopes, activeScopes, isolation)
      : { kind: 'waiting' }

  const values = useWriteOnlyValues()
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
  const stillEntered = useClearOnLeave(forget, values.filled)
  const [validation, setValidation] = useState('')
  const [submitted, setSubmitted] = useState(false)
  useUnsavedChanges(
    !submitted &&
      Boolean(
        name || purpose || groupId || scopeId || values.rows.some((row) => row.key || row.value),
      ),
    'New secret',
  )

  const needsMore =
    ['missing', 'failed', 'gone'].includes(isolationState.kind) ||
    (isolationState.kind === 'ready' && !isolation)
  const [moreOpen, setMoreOpen] = useState(needsMore)
  const [neededMore, setNeededMore] = useState(needsMore)
  if (needsMore !== neededMore) {
    setNeededMore(needsMore)
    if (needsMore) setMoreOpen(true)
  }
  const allowed =
    hasHealthyCurrentQueryData(groups) &&
    hasHealthyCurrentQueryData(scopes) &&
    groups.items.some((item) => item.id === group) &&
    activeScopes.some((item) => item.id === isolation)
  const required: [label: string, state: Requirement][] = [
    ['Resource group', groupState],
    ['Isolation scope', isolationState],
  ]
  const keys = values.rows.map((row) => row.key.trim()).filter(Boolean)
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (mutation.busy || !stillEntered()) return
        const error = validateValues(values.rows)
        const groupName = groups.items.find((item) => item.id === group)?.name
        const scopeName = activeScopes.find((item) => item.id === isolation)?.name
        if (!allowed || !groupName || !scopeName || !isResourceName(name) || error) {
          if (!allowed) setMoreOpen(true)
          setValidation(
            error ||
              (allowed
                ? `Name: ${resourceNameRule}`
                : 'Complete the required fields and select available values.'),
          )
          return
        }
        setValidation('')
        void mutation
          .run(
            (signal) =>
              createSecret(
                api.baseUrl,
                {
                  name,
                  purpose: purpose.trim(),
                  resourceGroup: groupName,
                  isolationScope: scopeName,
                  values: Object.fromEntries(values.rows.map((row) => [row.key, row.value])),
                },
                origin.credential(),
                api.tenantId,
                signal,
              ),
            async (created) => {
              values.restart([])
              setSubmitted(true)
              await origin.invalidate([
                ['secrets'],
                ['resource-groups'],
                ['overview'],
                ['search'],
                ['audit-records'],
              ])
              if (!origin.isCurrent()) return
              navigation.openResource(
                { resourceTypeId: secretType, resourceId: created.id },
                { replace: true },
              )
            },
          )
          .catch(() => {})
      }}
    >
      <fieldset className="create-layout__fields" disabled={mutation.busy}>
        <section className="panel" aria-label="Secret">
          <h2 className="panel__title">Secret</h2>
          <RequiredFieldsNote />
          <div className="field-pair">
            <Field label="Name" hint={resourceNameRule}>
              <input
                className="field__control"
                required
                autoComplete="off"
                spellCheck={false}
                maxLength={resourceNameMaximumLength}
                pattern={resourceNamePattern}
                value={name}
                onChange={(event) => setName(event.target.value)}
              />
            </Field>
            <Field
              label="Resource group"
              hint="Only resources of this group can use the secret."
              note={
                <RequirementNote
                  name="group"
                  state={groupState}
                  resource="secrets"
                  groupsWithoutPermission={Boolean(groups.resource?.length && !groups.items.length)}
                />
              }
            >
              <select
                className="field__control"
                required
                value={group}
                onChange={(event) => {
                  setGroupId(event.target.value)
                  setScopeId('')
                }}
              >
                <GroupOptions groups={groups.items} selected={group} state={groupState} />
              </select>
            </Field>
          </div>
          <Field label="Purpose" hint="For the people who find this secret later.">
            <input
              className="field__control"
              maxLength={500}
              value={purpose}
              onChange={(event) => setPurpose(event.target.value)}
            />
          </Field>
        </section>
        <section className="panel" aria-label="Keys and values">
          <h2 className="panel__title">Keys and values</h2>
          <p className="field__hint">
            You can switch to another window to copy values. They are cleared when you leave this
            form or stay away for 5 minutes.
          </p>
          <SecretValueFields
            rows={values.rows}
            onChange={values.setRows}
            cleared={values.cleared}
          />
        </section>
        <Disclosure title="More settings" open={moreOpen} onToggle={setMoreOpen}>
          <Field
            label="Isolation scope"
            hint="Only resources in the same scope can use the secret."
            note={<RequirementNote name="isolation" state={isolationState} resource="secrets" />}
          >
            <select
              className="field__control"
              required
              value={isolation}
              onChange={(event) => setScopeId(event.target.value)}
            >
              {!activeScopes.some((item) => item.id === isolation) && (
                <RequirementPlaceholder
                  state={isolationState}
                  choose="Select a scope"
                  waiting="Select a group first"
                />
              )}
              {activeScopes.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                  {item.isDefault ? ' (default)' : ''}
                </option>
              ))}
            </select>
          </Field>
        </Disclosure>
        {!moreOpen && allowed && (
          <p className="field__hint">
            {scopeId ? 'Settings' : 'Defaults'}:{' '}
            {activeScopes.find((item) => item.id === isolation)?.name} scope.
          </p>
        )}
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>Secret</dt>
            <dd>
              {name || 'No name yet,'} in{' '}
              {groups.items.find((item) => item.id === group)?.name ?? 'no group yet'}
            </dd>
          </div>
          <div>
            <dt>Keys</dt>
            <dd>{keys.join(', ') || 'No keys yet'}</dd>
          </div>
          <div>
            <dt>Used by</dt>
            <dd>Nothing yet. You choose the resources on the page of the secret.</dd>
          </div>
        </dl>
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <MissingRequirements fields={required} />
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={mutation.busy || required.some(([, state]) => isBlocking(state))}
          >
            {mutation.busy ? 'Creating…' : 'Create secret'}
          </Button>
          {(Boolean(mutation.error) ||
            required.some(([, { kind }]) => kind === 'failed' || kind === 'missing')) && (
            <Button
              onClick={() => {
                void groups.refresh()
                void scopes.refresh()
              }}
            >
              Refresh choices
            </Button>
          )}
          <a className="button" href={navigation.href('secrets')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
