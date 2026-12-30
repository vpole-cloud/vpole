// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import {
  ApiError,
  createPostgresCluster,
  fetchPostgresCapabilities,
  validationMessage,
} from '../../api'
import { computeQuotas, fieldRefusal } from '../../data/fieldRefusal'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { quotaRefusal } from '../../data/quotaRefusal'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { isBlocking, requirement, type Requirement } from '../../data/requirements'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useResourceChoices } from '../../data/useResourceChoices'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards, type Choice } from '../../ui/ChoiceCards'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Disclosure } from '../../ui/Disclosure'
import { GroupOptions } from '../../ui/GroupOptions'
import {
  MissingRequirements,
  RequirementMessage,
  RequirementNote,
  RequirementPlaceholder,
  type RequirementName,
} from '../../ui/Requirement'
import { CreatePage } from '../../ui/ResourcePage'
import { postgresReplicationLabels } from './configurationModel'
import { postgresList, postgresType } from './pages'
import { generatePassword } from './password'
import { postgresPermissions } from './permissions'
import { reliabilityOf, reliabilityValues, type Reliability } from './reliability'
import type { PostgresReplicationMode } from './types'

const reliabilityChoices: Choice<Reliability>[] = [
  {
    value: 'One',
    title: 'One instance',
    description: 'For development. The database stops while its node restarts.',
    detail: '1 instance',
  },
  {
    value: 'High',
    title: 'High availability',
    description:
      'For production. Another instance takes over after a failure. It needs three different hosts, and each write waits for a second instance.',
    detail: '3 instances',
  },
]
const passwordChoices: Choice<'generated' | 'own'>[] = [
  {
    value: 'generated',
    title: 'Generate a password',
    description: 'You can see and copy it on the page of the database.',
  },
  { value: 'own', title: 'Set my own password', description: 'It stays only in this form.' },
]
/** The fields under "More settings", as the API names them in its errors. */
const moreFields = [
  'Version',
  'Placement.IsolationScope',
  'Storage.Profile',
  'Instances',
  'ReplicationMode',
  'Password',
]
const defaultStorage = 10

export function NewPostgresPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: postgresList, href: navigation.href('postgres') }}
      title="New database"
      description="A PostgreSQL database that the CloudNativePG operator runs."
      permission={postgresPermissions.write}
    >
      <NewPostgresForm />
    </CreatePage>
  )
}

/** The applications that can ask for a database, by type. */
const applications: Record<string, string> = {
  'pole/web-service': 'web service',
  'pole/function-app': 'function',
}

function NewPostgresForm() {
  const { api, navigation, tenant } = useAppServices()
  const origin = useProviderInvalidation(api)
  const capabilities = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'capabilities'],
    load: (signal) =>
      fetchPostgresCapabilities(api.baseUrl, origin.credential(), api.tenantId, signal),
  })
  // The application that asked for a database gets its new one offered. Its type must be a known one, so the way back
  // always leads to a page of this console.
  const [asked] = useState(() => {
    const query = new URLSearchParams(navigation.search)
    const [id, type] = [query.get('connectTo'), query.get('connectType') ?? '']
    return id && Object.hasOwn(applications, type) ? { id, type } : null
  })
  const back = asked && {
    resourceTypeId: asked.type,
    resourceId: asked.id,
    section: 'connections',
    item: 'new',
  }
  const [name, setName] = useState('')
  const [groupId, setGroupId] = useState('')
  const [isolationScopeId, setIsolationScopeId] = useState('')
  const [computeId, setComputeId] = useState('')
  const [storageId, setStorageId] = useState('')
  const {
    requirements,
    groupsWithoutPermission,
    blocked,
    refresh,
    groups,
    scopes,
    cluster,
    compute,
    group,
    isolation,
    computeProfile,
    storageProfile,
    profiles: storageProfiles,
    names,
    allowed: choicesReady,
  } = useResourceChoices(api, postgresType, postgresPermissions.write, {
    groupId,
    isolationScopeId,
    computeProfileId: computeId,
    storageProfileId: storageId,
  })
  const [version, setVersion] = useState<number | null>(null)
  const versions = capabilities.resource
    ? Array.from(
        { length: Math.max(0, capabilities.resource.to - capabilities.resource.from + 1) },
        (_, index) => ({ id: String(capabilities.resource!.from + index) }),
      )
    : []
  const [{ instances, replicationMode }, setReliability] = useState(reliabilityValues.One)
  const [chosenSize, setSize] = useState<number | null>(null)
  /** Null while vPole generates the password. */
  const [ownPassword, setOwnPassword] = useState<string | null>(null)
  const [validation, setValidation] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const mutation = useScopedMutation(`${origin.identity}:create-postgres`)
  const reliability = reliabilityOf({ instances, replicationMode })
  const more = Boolean(isolationScopeId || storageId || version || ownPassword !== null)
  const dirty =
    !submitted &&
    Boolean(name || groupId || computeId || more || reliability !== 'One' || chosenSize !== null)
  useUnsavedChanges(dirty, 'New database')

  const versionRequirement = requirement(capabilities, versions, version ? String(version) : '')
  // A chosen version that is no longer offered must be chosen again; the form never replaces it silently.
  const selectedVersion =
    versionRequirement.kind === 'gone' ? undefined : (version ?? capabilities.resource?.to)
  const profile = storageProfiles.find((item) => item.id === storageProfile)
  const minimumSize = Math.max(1, profile?.sizeLimits?.minSizeGb ?? 1)
  const maximumSize = profile?.sizeLimits?.maxSizeGb ?? Infinity
  const size = chosenSize ?? Math.min(Math.max(defaultStorage, minimumSize), maximumSize)
  const validSize = Number.isInteger(size) && size >= minimumSize && size <= maximumSize
  const canReadCredentials = tenant.can(postgresPermissions.credentialsRead, {
    resourceGroupId: group,
  })

  // "More settings" opens when something in it needs the user: a choice without a default or a refusal.
  const undecided = (state: Requirement, chosen: unknown) =>
    ['missing', 'failed', 'gone'].includes(state.kind) || (state.kind === 'ready' && !chosen)
  const needsMore =
    undecided(requirements.isolation, isolation) ||
    undecided(requirements.storage, storageProfile) ||
    undecided(versionRequirement, selectedVersion)
  const [moreOpen, setMoreOpen] = useState(needsMore)
  const [neededMore, setNeededMore] = useState(needsMore)
  if (needsMore !== neededMore) {
    setNeededMore(needsMore)
    if (needsMore) setMoreOpen(true)
  }

  const fieldError = (field: string, quotas: string[] = []) => {
    const message = fieldRefusal(mutation.error, field, quotas)
    return message && <span className="field-error">{message}</span>
  }
  // Every instance has its own disk, so the refused amount is not the number in the field. The sentence goes away with
  // the numbers that it is about.
  const refusal = mutation.error instanceof ApiError ? mutation.error.quota : undefined
  const refusedDisks =
    refusal?.key === 'StorageGb' && instances > 1 && refusal.requested === instances * size
      ? `${instances} instances with ${size} GiB each need ${refusal.requested} GiB.`
      : ''
  const note = (field: RequirementName, chosen: string) =>
    requirements[field].kind === 'ready' && !chosen ? (
      <span className="field-missing">There is no default. Select one.</span>
    ) : (
      <RequirementNote
        name={field}
        state={requirements[field]}
        resource="PostgreSQL"
        groupsWithoutPermission={groupsWithoutPermission}
      />
    )
  const required: [label: string, state: Requirement][] = [
    ['Resource group', requirements.group],
    ['Isolation scope', requirements.isolation],
    ['Version', versionRequirement],
    ['Storage profile', requirements.storage],
    ['Compute profile', requirements.compute],
  ]
  // A refusal can mean that a choice is gone. Without a realtime connection nothing else rereads them.
  const rereadable =
    Boolean(mutation.error) ||
    required.some(([, { kind }]) => kind === 'failed' || kind === 'missing')
  const passwordSummary =
    ownPassword !== null
      ? 'your own'
      : canReadCredentials
        ? 'generated; you can see it on the page of the database'
        : 'generated, but your access does not let you see it'

  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (mutation.busy || cluster.paused) return
        if (!isResourceName(name.trim())) {
          setValidation(`Name: ${resourceNameRule}`)
          return
        }
        const incomplete =
          !hasHealthyCurrentQueryData(capabilities) ||
          !choicesReady ||
          versionRequirement.kind !== 'ready' ||
          !selectedVersion ||
          !Number.isInteger(instances) ||
          instances < 1 ||
          (replicationMode === 'SynchronousHa' && instances < 3) ||
          ownPassword === ''
        if (incomplete || !validSize) {
          if (incomplete) setMoreOpen(true)
          setValidation(
            replicationMode === 'SynchronousHa' && instances < 3
              ? 'Synchronous HA needs at least three instances.'
              : 'Complete the required fields and select available values.',
          )
          return
        }
        setValidation('')
        void mutation
          .run(
            async (signal) => {
              const created = await createPostgresCluster(
                api.baseUrl,
                {
                  name: name.trim(),
                  resourceGroup: names.resourceGroup,
                  version: selectedVersion,
                  instances,
                  replicationMode,
                  placement: {
                    isolationScope: names.isolationScope,
                    computeProfile: names.computeProfile,
                  },
                  storage: { sizeGb: size, profile: names.storageProfile },
                  // A generated password exists only in this request; the server keeps it encrypted.
                  password: ownPassword ?? generatePassword(),
                },
                origin.credential(),
                api.tenantId,
                signal,
              )
              await origin.invalidate([
                ['postgres'],
                ['resource-groups'],
                ['overview'],
                ['search'],
                ['audit-records'],
              ])
              return created
            },
            (cluster) => {
              if (!origin.isCurrent()) return
              setOwnPassword(null)
              setSubmitted(true)
              navigation.openResource(
                back
                  ? { ...back, query: { type: postgresType, resource: cluster.id } }
                  : { resourceTypeId: postgresType, resourceId: cluster.id },
                { replace: true },
              )
            },
          )
          .catch((error: unknown) => {
            if (moreFields.some((field) => fieldRefusal(error, field))) setMoreOpen(true)
          })
      }}
    >
      <ClusterPauseNotice cluster={cluster} onCheck={refresh} />
      <fieldset className="create-layout__fields" disabled={mutation.busy || cluster.paused}>
        <section className="panel" aria-label="Database">
          <h2 className="panel__title">Database</h2>
          <RequiredFieldsNote />
          <div className="field-pair">
            <Field label="Name" hint={resourceNameRule}>
              <input
                className="field__control"
                required
                maxLength={resourceNameMaximumLength}
                pattern={resourceNamePattern}
                value={name}
                onChange={(event) => setName(event.target.value)}
                aria-invalid={Boolean(validationMessage(mutation.error, 'Name'))}
              />
              {fieldError('Name')}
            </Field>
            <Field label="Resource group" note={note('group', group)}>
              <select
                className="field__control"
                value={group}
                onChange={(event) => {
                  setGroupId(event.target.value)
                  setIsolationScopeId('')
                }}
                required
              >
                <GroupOptions groups={groups.items} selected={group} state={requirements.group} />
              </select>
              {fieldError('ResourceGroup')}
            </Field>
          </div>
        </section>
        <section className="panel" aria-label="Reliability and size">
          <h2 className="panel__title">Reliability</h2>
          <ChoiceCards
            label="Reliability"
            value={reliability}
            choices={
              reliability === 'Custom'
                ? [
                    ...reliabilityChoices,
                    {
                      value: 'Custom',
                      title: 'Custom',
                      description: `${postgresReplicationLabels[replicationMode]}, set under More settings.`,
                      detail: `${instances} ${instances === 1 ? 'instance' : 'instances'}`,
                    },
                  ]
                : reliabilityChoices
            }
            onChange={(choice) => {
              if (choice !== 'Custom') setReliability(reliabilityValues[choice])
            }}
          />
          {quotaRefusal(mutation.error, ['WorkloadInstances']) && (
            <span className="field-error">
              {quotaRefusal(mutation.error, ['WorkloadInstances'])}
            </span>
          )}
          <div className="field-pair">
            <Field
              label="Storage per instance (GiB)"
              hint={`It can grow later, but not shrink. ${
                maximumSize < Infinity
                  ? `From ${minimumSize} to ${maximumSize} GiB.`
                  : `At least ${minimumSize} GiB.`
              }`}
              required
            >
              <input
                className="field__control"
                type="number"
                min={minimumSize}
                max={maximumSize < Infinity ? maximumSize : undefined}
                step="1"
                value={size}
                onChange={(event) => setSize(Number(event.target.value))}
              />
              {fieldError('StorageSizeGb', ['StorageGb'])}
              {refusedDisks && <span className="field-error">{refusedDisks}</span>}
            </Field>
            <Field label="Compute profile" note={note('compute', computeProfile)}>
              <select
                className="field__control"
                value={computeProfile}
                onChange={(event) => setComputeId(event.target.value)}
                required
              >
                <RequirementPlaceholder state={requirements.compute} choose="Select a profile" />
                {compute.resource?.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}
                    {item.isDefault ? ' (default)' : ''}: {item.resources.requests.cpuMillis} mCPU,{' '}
                    {item.resources.requests.memoryMi} MiB
                  </option>
                ))}
              </select>
              {fieldError('Placement.ComputeProfile', computeQuotas)}
            </Field>
          </div>
        </section>
        <Disclosure
          title="More settings"
          closed={
            choicesReady &&
            selectedVersion &&
            `${more || reliability === 'Custom' ? 'Settings' : 'Defaults'}: ${[
              `PostgreSQL ${selectedVersion}`,
              postgresReplicationLabels[replicationMode].toLowerCase().replace('ha', 'HA'),
              `${scopes.items.find((item) => item.id === isolation)?.name} scope`,
              profile?.displayName,
              ownPassword === null ? 'a generated password' : 'your own password',
            ].join(', ')}.`
          }
          open={moreOpen}
          onToggle={setMoreOpen}
        >
          <div className="field-pair">
            <Field
              label="Version"
              note={
                <RequirementMessage
                  state={versionRequirement}
                  plural="PostgreSQL versions"
                  singular="PostgreSQL version"
                  missing="No PostgreSQL version is available. A platform administrator can enable one."
                />
              }
            >
              <select
                className="field__control"
                value={selectedVersion ?? ''}
                onChange={(event) => setVersion(Number(event.target.value))}
                required
              >
                {!selectedVersion && (
                  <RequirementPlaceholder state={versionRequirement} choose="Select a version" />
                )}
                {versions.map(({ id }) => (
                  <option key={id} value={id}>
                    PostgreSQL {id}
                  </option>
                ))}
              </select>
              {fieldError('Version')}
            </Field>
            <Field
              label="Isolation scope"
              note={note('isolation', isolation)}
              hint="Resources in the same scope share a runtime boundary."
            >
              <select
                className="field__control"
                required
                value={isolation}
                onChange={(event) => setIsolationScopeId(event.target.value)}
              >
                {!scopes.items.some((item) => item.id === isolation) && (
                  <RequirementPlaceholder
                    state={requirements.isolation}
                    choose="Select a scope"
                    waiting="Select a group first"
                  />
                )}
                {scopes.items.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.name}
                    {item.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {fieldError('Placement.IsolationScope')}
            </Field>
            <Field label="Storage profile" note={note('storage', storageProfile)}>
              <select
                className="field__control"
                value={storageProfile}
                onChange={(event) => setStorageId(event.target.value)}
                required
              >
                <RequirementPlaceholder state={requirements.storage} choose="Select a profile" />
                {storageProfiles.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}
                    {item.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {fieldError('Storage.Profile')}
            </Field>
            <Field
              label="Replication mode"
              hint="Synchronous HA needs at least three instances on separate hosts and waits for a standby before it acknowledges a write."
            >
              <select
                className="field__control"
                value={replicationMode}
                onChange={(event) =>
                  setReliability({
                    instances,
                    replicationMode: event.target.value as PostgresReplicationMode,
                  })
                }
              >
                {Object.entries(postgresReplicationLabels).map(([value, label]) => (
                  <option key={value} value={value}>
                    {label}
                  </option>
                ))}
              </select>
              {fieldError('ReplicationMode')}
            </Field>
            <Field label="Instances" required>
              <input
                className="field__control"
                type="number"
                min="1"
                step="1"
                value={instances}
                onChange={(event) =>
                  setReliability({ instances: Number(event.target.value), replicationMode })
                }
              />
              {fieldError('Instances')}
            </Field>
          </div>
          <h3>Password of the user postgres</h3>
          <ChoiceCards
            label="Password"
            choices={passwordChoices}
            value={ownPassword === null ? 'generated' : 'own'}
            onChange={(choice) => setOwnPassword(choice === 'own' ? '' : null)}
          />
          {ownPassword !== null && (
            <Field label="Database password">
              <input
                className="field__control"
                type="password"
                autoComplete="new-password"
                value={ownPassword}
                onChange={(event) => setOwnPassword(event.target.value)}
                required
              />
            </Field>
          )}
          {fieldError('Password')}
        </Disclosure>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>Database</dt>
            <dd>
              {name.trim() || 'No name yet,'} in{' '}
              {groups.items.find((item) => item.id === group)?.name ?? 'no group yet'}
            </dd>
          </div>
          <div>
            <dt>Instances</dt>
            <dd>
              {instances} with {size} GiB{' '}
              {instances === 1 ? '' : `each, ${instances * size} GiB in total`}
            </dd>
          </div>
          <div>
            <dt>Password</dt>
            <dd>
              {passwordSummary}
              {ownPassword === null && !canReadCredentials && (
                <>
                  .{' '}
                  <Button
                    onClick={() => {
                      setOwnPassword('')
                      setMoreOpen(true)
                    }}
                  >
                    Set my own password
                  </Button>
                </>
              )}
            </dd>
          </div>
        </dl>
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <MissingRequirements fields={required} />
        {asked && (
          <p className="field__hint">
            After that you connect the {applications[asked.type]} to this database.
          </p>
        )}
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={mutation.busy || cluster.paused || blocked || isBlocking(versionRequirement)}
          >
            {mutation.busy ? 'Creating…' : 'Create database'}
          </Button>
          {rereadable && (
            <Button
              onClick={() => {
                refresh()
                void capabilities.refresh()
              }}
            >
              Refresh choices
            </Button>
          )}
          <a
            className="button"
            href={back ? navigation.resourceHref(back) : navigation.href('postgres')}
          >
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
