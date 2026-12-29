// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchIsolationScopes } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { eligibilityKeys } from '../../data/queryKeys'
import { isBlocking, requirement, type Requirement } from '../../data/requirements'
import {
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useRequestedGroup } from '../../data/useRequestedGroup'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { GroupOptions } from '../../ui/GroupOptions'
import { MissingRequirements, RequirementNote, RequirementPlaceholder } from '../../ui/Requirement'
import { CreatePage } from '../../ui/ResourcePage'
import { secretPermissions } from '../secrets/permissions'
import {
  AuthorityFields,
  EndpointField,
  HeaderFields,
  PlainAddressNotice,
  plainAddressHeaders,
  ProtocolChoice,
  SecretsNotAllowed,
  systemAuthority,
} from './ConnectionFields'
import {
  effective,
  isPlain,
  noSecretKey,
  problemsOf,
  settingsOf,
  withSecret,
  type Connection,
} from './connection'
import { focusProblem } from './focusProblem'
import { NewSecretDialog } from './NewSecretDialog'
import { telemetryList, telemetryType } from './pages'
import { telemetryPermissions } from './permissions'
import { isNameTaken, refusedConnection } from './refusals'
import { useTelemetryClient } from './useDestinations'
import { useSecretChoices } from './useSecretChoices'
import { useTelemetryWrites } from './useTelemetryWrites'

export function NewDestinationPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: telemetryList, href: navigation.href(navigation.viewId) }}
      title="New destination"
      permission={telemetryPermissions.write}
    >
      <NewDestinationForm />
    </CreatePage>
  )
}

const nothing: Connection = {
  endpoint: '',
  protocol: 'HttpProtobuf',
  headers: [],
  authority: null,
}
const list = new Intl.ListFormat('en')

function NewDestinationForm() {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { client } = useTelemetryClient()
  const writes = useTelemetryWrites()
  const [name, setName] = useState('')
  const [groupId, setGroupId] = useState('')
  const [scopeId, setScopeId] = useState('')
  const [entered, setEntered] = useState(nothing)
  const [checked, setChecked] = useState(false)
  const [saved, setSaved] = useState(false)
  const [moreOpen, setMoreOpen] = useState(false)
  const [creatingSecret, setCreatingSecret] = useState(false)
  const [created, setCreated] = useState<{ index: number } | null>(null)

  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(api.tenantId),
    permits: (resourceGroupId) => tenant.can(telemetryPermissions.write, { resourceGroupId }),
  })
  const requestedGroup = useRequestedGroup()
  const selectedGroup = groupId || requestedGroup || groups.items[0]?.id || ''
  const group = groups.items.find((item) => item.id === selectedGroup)
  const scopes = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.scopes(selectedGroup),
    enabled: Boolean(selectedGroup),
    realtime: groupInterests(api.tenantId, selectedGroup || undefined),
    resourceGroupId: selectedGroup || undefined,
    load: (signal) =>
      fetchIsolationScopes(api.baseUrl, selectedGroup, credential(), api.tenantId, signal),
  })
  const activeScopes = (scopes.resource ?? []).filter((item) => item.lifecycle === 'active')
  const isolation = scopeId || activeScopes.find((item) => item.isDefault)?.id || ''
  const groupState = requirement(groups, groups.items, selectedGroup)
  const isolationState: Requirement =
    groupState.kind === 'ready' && selectedGroup
      ? requirement(scopes, activeScopes, isolation)
      : { kind: 'waiting' }
  const needsScope =
    ['missing', 'failed', 'gone'].includes(isolationState.kind) ||
    (isolationState.kind === 'ready' && !isolation)
  const [neededScope, setNeededScope] = useState(needsScope)
  if (needsScope !== neededScope) {
    setNeededScope(needsScope)
    if (needsScope) setMoreOpen(true)
  }
  const required: [label: string, state: Requirement][] = [
    ['Resource group', groupState],
    ['Isolation scope', isolationState],
  ]

  const secrets = useSecretChoices(selectedGroup, isolation)
  const mayUseSecrets = tenant.can(secretPermissions.write, { resourceGroupId: selectedGroup })
  // Without the fields for secrets nobody could complete or remove what was entered in them.
  const connection = mayUseSecrets ? entered : { ...entered, headers: [], authority: null }
  const change = (values: Partial<Connection>) => {
    // A refusal is about the values that were sent.
    writes.clearError()
    setEntered((before) => ({ ...before, ...values }))
  }
  /** Another group or scope has other secrets. */
  const forgetSecrets = () =>
    change({
      headers: entered.headers.map((row) => ({ ...row, ...noSecretKey })),
      authority: entered.authority && noSecretKey,
    })
  useUnsavedChanges(
    !saved && Boolean(name || groupId || scopeId || entered !== nothing),
    'New destination',
  )

  const sent = effective(connection)
  const plain = isPlain(connection.endpoint)
  const problems = problemsOf(connection)
  const refused = refusedConnection(writes.error, connection)
  const errorOf = (field: keyof Connection) =>
    (checked && problems[field]) || refused[field] || undefined
  const nameError = isNameTaken(writes.error)
    ? 'This tenant already has a destination with this name.'
    : ''
  // It stays open while the reader corrects the refused part.
  const [shownError, setShownError] = useState<unknown>(null)
  if (writes.error !== shownError) {
    setShownError(writes.error)
    if (refused.authority) setMoreOpen(true)
  }
  const shownBeside = Boolean(nameError || Object.values(refused).some(Boolean))
  const read = [...sent.headers, ...(sent.authority ? [sent.authority] : [])].filter(
    (item) => item.secretId && item.key,
  )
  const keys = [
    ...new Set(
      read.map(
        ({ secretId, key }) => `the key ${key} of ${secrets.nameOf(secretId) ?? 'a secret'}`,
      ),
    ),
  ]
  return (
    <>
      <form
        className="create-layout"
        onSubmit={(event) => {
          event.preventDefault()
          if (writes.busy) return
          setChecked(true)
          if (problems.authority || !isolation) setMoreOpen(true)
          if (Object.values(problems).some(Boolean) || !group || !isolation) {
            focusProblem(event.currentTarget)
            return
          }
          writes.run(
            (signal) =>
              client.create(
                {
                  name,
                  resourceGroupId: group.id,
                  isolationScopeId: isolation,
                  settings: settingsOf(connection),
                },
                signal,
              ),
            {
              message: `${name} is created. Nothing is sent there yet.`,
              accepted: ({ id }) => {
                setSaved(true)
                navigation.openResource(
                  { resourceTypeId: telemetryType, resourceId: id },
                  { replace: true },
                )
              },
            },
          )
        }}
      >
        <fieldset className="create-layout__fields" disabled={writes.busy}>
          <section className="panel telemetry-stack" aria-label="Destination">
            <h2 className="panel__title">Destination</h2>
            <RequiredFieldsNote />
            <div className="field-pair">
              <Field label="Name" hint={`${resourceNameRule} It cannot change later.`}>
                <input
                  className="field__control"
                  required
                  autoComplete="off"
                  spellCheck={false}
                  maxLength={resourceNameMaximumLength}
                  pattern={resourceNamePattern}
                  aria-invalid={Boolean(nameError)}
                  value={name}
                  onChange={(event) => {
                    writes.clearError()
                    setName(event.target.value)
                  }}
                />
                {nameError && <span className="field-error">{nameError}</span>}
              </Field>
              <Field
                label="Resource group"
                hint="Services of other groups can use the destination too."
                note={
                  <RequirementNote
                    name="group"
                    state={groupState}
                    resource="telemetry destinations"
                    groupsWithoutPermission={Boolean(
                      groups.resource?.length && !groups.items.length,
                    )}
                  />
                }
              >
                <select
                  className="field__control"
                  required
                  value={selectedGroup}
                  onChange={(event) => {
                    setGroupId(event.target.value)
                    setScopeId('')
                    forgetSecrets()
                  }}
                >
                  <GroupOptions groups={groups.items} selected={selectedGroup} state={groupState} />
                </select>
              </Field>
            </div>
            <EndpointField
              value={connection.endpoint}
              onChange={(endpoint) => change({ endpoint })}
              error={errorOf('endpoint')}
            />
            <ProtocolChoice
              value={connection.protocol}
              onChange={(protocol) => change({ protocol })}
            />
            {plain && <PlainAddressNotice />}
          </section>
          <section className="panel telemetry-stack" aria-label="Headers">
            <h2 className="panel__title">Headers</h2>
            {plain ? (
              <p className="field__hint">{plainAddressHeaders}</p>
            ) : mayUseSecrets ? (
              <>
                <p className="field__hint">
                  For example Authorization. The value comes from a secret, so vPole never shows it.
                </p>
                <HeaderFields
                  rows={connection.headers}
                  onChange={(headers) => change({ headers })}
                  secrets={secrets}
                  error={errorOf('headers')}
                  created={created}
                  onCreatedShown={() => setCreated(null)}
                  onNewSecret={() => setCreatingSecret(true)}
                />
              </>
            ) : (
              <SecretsNotAllowed />
            )}
          </section>
          <Disclosure
            title="More settings"
            closed={
              !needsScope && isolation
                ? `${
                    plain
                      ? 'No certificate'
                      : connection.authority
                        ? 'Own certificate authority'
                        : `Certificates: ${systemAuthority.toLowerCase()}`
                  }. Isolation scope: ${activeScopes.find((item) => item.id === isolation)?.name}.`
                : undefined
            }
            open={moreOpen}
            onToggle={setMoreOpen}
          >
            <div className="telemetry-stack">
              {!plain && (
                <div>
                  <p className="field__label">Certificates</p>
                  <AuthorityFields
                    value={connection.authority}
                    onChange={(authority) => change({ authority })}
                    secrets={secrets}
                    mayUseSecrets={mayUseSecrets}
                    error={errorOf('authority')}
                  />
                </div>
              )}
              <Field
                label="Isolation scope"
                hint="Only secrets of this scope can be used. It cannot change later."
                note={
                  <RequirementNote
                    name="isolation"
                    state={isolationState}
                    resource="telemetry destinations"
                  />
                }
              >
                <select
                  className="field__control"
                  required
                  value={isolation}
                  onChange={(event) => {
                    setScopeId(event.target.value)
                    forgetSecrets()
                  }}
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
            </div>
          </Disclosure>
        </fieldset>
        <section className="panel create-layout__summary" aria-label="What will be created">
          <h2 className="panel__title">What will be created</h2>
          <dl className="create-summary">
            <div>
              <dt>Destination</dt>
              <dd>
                {name || 'No name yet,'} in {group?.name ?? 'no group yet'}
              </dd>
            </div>
            <div>
              <dt>Credentials</dt>
              <dd>
                {keys.length
                  ? `vPole reads ${list.format(keys)}. Services never see ${keys.length === 1 ? 'it' : 'them'}.`
                  : 'None'}
              </dd>
            </div>
            <div>
              <dt>Data</dt>
              <dd>Nothing is sent until a service or a group uses it.</dd>
            </div>
          </dl>
          {writes.error instanceof Error && !shownBeside && (
            <Notice tone="error">{writes.error.message}</Notice>
          )}
          {(shownBeside || (checked && Object.values(problems).some(Boolean))) && (
            <Notice tone="error">Look at the messages beside the fields.</Notice>
          )}
          <MissingRequirements fields={required} />
          <div className="create-layout__actions">
            <Button
              variant="primary"
              type="submit"
              disabled={writes.busy || required.some(([, state]) => isBlocking(state))}
            >
              {writes.busy ? 'Creating…' : 'Create destination'}
            </Button>
            {required.some(([, { kind }]) => kind === 'failed' || kind === 'missing') && (
              <Button
                onClick={() => {
                  void groups.refresh()
                  void scopes.refresh()
                }}
              >
                Refresh choices
              </Button>
            )}
            <a className="button" href={navigation.href(navigation.viewId)}>
              Cancel
            </a>
          </div>
        </section>
      </form>
      {creatingSecret && mayUseSecrets && group && isolation && (
        <NewSecretDialog
          group={group}
          isolationScopeId={isolation}
          onClose={() => setCreatingSecret(false)}
          onCreated={(secret) => {
            const { rows, index } = withSecret(connection.headers, {
              secretId: secret.id,
              key: secret.keyNames[0],
            })
            secrets.add(secret)
            change({ headers: rows })
            setCreated({ index })
            setCreatingSecret(false)
          }}
        />
      )}
    </>
  )
}
