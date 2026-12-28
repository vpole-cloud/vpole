// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import {
  ApiError,
  createSeaweedFS,
  fetchPostgresManagedDatabaseCandidates,
  getSeaweedFSCapacity,
  validationMessage,
} from '../../api'
import { quotaRefusal } from '../../data/quotaRefusal'
import { isBlocking, requirement, type Requirement } from '../../data/requirements'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { computeQuotas, fieldRefusal } from '../../data/fieldRefusal'
import { parseTags } from '../../data/tags'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useResourceChoices } from '../../data/useResourceChoices'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards, type Choice } from '../../ui/ChoiceCards'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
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
import { postgresPermissions } from '../postgres/permissions'
import { modeLabels, seaweedFSList } from './pages'
import { seaweedFSPermissions } from './permissions'
import { seaweedFSType, type SeaweedFSMode } from './types'

/** The quotas that each field decides about. */
const fieldQuotas: Record<string, readonly string[]> = {
  'Storage.SizeGb': ['StorageGb'],
  'Placement.ComputeProfile': computeQuotas,
}
/** The fields under "More settings", as the API names them in its errors. */
const moreFields = [
  'Metadata.PostgresCluster',
  'Placement.IsolationScope',
  'Storage.Profile',
  'Placement.ComputeProfile',
  'Tags',
]
/** Refusals that name no field, although a choice under "More settings" caused them. */
const moreCodes = [
  'seaweedfs.runtime-class-unsupported',
  'seaweedfs.metadata-postgres-unavailable',
  'seaweedfs.metadata-postgres-ineligible',
]
const refusalAt = (error: unknown, field: string) => fieldRefusal(error, field, fieldQuotas[field])
const maximumSize = 16384

const modes: Choice<SeaweedFSMode>[] = [
  {
    value: 'SingleNode',
    title: modeLabels.SingleNode,
    description: 'One copy of every file. While its node is down, nobody can reach the files.',
    detail: '1 node',
  },
  {
    value: 'Replicated',
    title: modeLabels.Replicated,
    description:
      'Two copies of every file on different nodes, so the loss of one node loses no file.',
    detail: '3 nodes',
  },
]

export function NewSeaweedFSPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: seaweedFSList, href: navigation.href('seaweedfs') }}
      title="New SeaweedFS instance"
      description="Storage for files that applications read over the S3 protocol."
      permission={seaweedFSPermissions.write}
    >
      <NewSeaweedFSForm />
    </CreatePage>
  )
}

function NewSeaweedFSForm() {
  const { api, navigation, tenant } = useAppServices()
  const origin = useProviderInvalidation(api)
  const [name, setName] = useState('')
  const [groupId, setGroupId] = useState('')
  const [size, setSize] = useState(1)
  const [isolationScopeId, setIsolationScopeId] = useState('')
  const [computeId, setComputeId] = useState('')
  const [storageId, setStorageId] = useState('')
  const [tags, setTags] = useState('')
  const [validation, setValidation] = useState('')
  const [submitted, setSubmitted] = useState(false)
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
    profiles,
    names,
    allowed,
  } = useResourceChoices(api, seaweedFSType, seaweedFSPermissions.write, {
    groupId,
    isolationScopeId,
    computeProfileId: computeId,
    storageProfileId: storageId,
  })
  const [mode, setMode] = useState<SeaweedFSMode>('SingleNode')
  const [ownCluster, setOwnCluster] = useState(true)
  const [postgresId, setPostgresId] = useState('')
  const sharesCluster = mode === 'Replicated' && !ownCluster
  const candidates = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'metadata-candidates'],
    enabled: sharesCluster && Boolean(api.tenantId),
    load: (signal) =>
      fetchPostgresManagedDatabaseCandidates(
        api.baseUrl,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  // vPole adds a database to the chosen cluster, which changes it in its own group.
  const clusters = (candidates.resource ?? []).filter((item) =>
    tenant.can(postgresPermissions.write, { resourceGroupId: item.resourceGroupId }),
  )
  const clusterRequirement: Requirement = sharesCluster
    ? requirement(candidates, clusters, postgresId)
    : { kind: 'ready' }
  const postgresCluster =
    sharesCluster && candidates.isCurrent
      ? clusters.find((item) => item.id === postgresId)
      : undefined
  const validSize = Number.isInteger(size) && size >= 1 && size <= maximumSize
  const capacity = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'capacity', mode, size, sharesCluster],
    enabled: Boolean(api.tenantId) && validSize,
    load: (signal) =>
      getSeaweedFSCapacity(
        { ...api, token: origin.credential() },
        mode,
        size,
        sharesCluster,
        signal,
      ),
  })
  const mutation = useScopedMutation(`${origin.identity}:create-seaweedfs`)
  const more = Boolean(isolationScopeId || storageId || computeId || tags || sharesCluster)
  useUnsavedChanges(
    !submitted && Boolean(name || groupId || more || size !== 1 || mode !== 'SingleNode'),
    'New SeaweedFS instance',
  )

  // "More settings" opens when something in it needs the user: a choice without a default or a refusal.
  const undecided = (state: Requirement, chosen: string) =>
    ['missing', 'failed', 'gone'].includes(state.kind) || (state.kind === 'ready' && !chosen)
  const needsMore =
    undecided(requirements.isolation, isolation) ||
    undecided(requirements.storage, storageProfile) ||
    undecided(requirements.compute, computeProfile) ||
    (sharesCluster && undecided(clusterRequirement, postgresId))
  const [moreOpen, setMoreOpen] = useState(needsMore)
  const [neededMore, setNeededMore] = useState(needsMore)
  if (needsMore !== neededMore) {
    setNeededMore(needsMore)
    if (needsMore) setMoreOpen(true)
  }

  const fieldError = (field: string) => {
    const message = refusalAt(mutation.error, field)
    return message && <span className="field-error">{message}</span>
  }
  const podRefusal = quotaRefusal(mutation.error, ['WorkloadInstances'])
  const note = (field: RequirementName, chosen: string) =>
    requirements[field].kind === 'ready' && !chosen ? (
      <span className="field-missing">There is no default. Select one.</span>
    ) : (
      <RequirementNote
        name={field}
        state={requirements[field]}
        resource="SeaweedFS"
        groupsWithoutPermission={groupsWithoutPermission}
      />
    )
  const required: [label: string, state: Requirement][] = [
    ['Resource group', requirements.group],
    ['Isolation scope', requirements.isolation],
    ['Storage profile', requirements.storage],
    ['Compute profile', requirements.compute],
    ['PostgreSQL cluster', clusterRequirement],
  ]
  // A refusal can mean that a choice is gone. Without a realtime connection nothing else rereads them.
  const rereadable =
    Boolean(mutation.error) ||
    required.some(([, { kind }]) => kind === 'failed' || kind === 'missing')
  const chosenCompute = compute.resource?.find((item) => item.id === computeProfile)
  const chosenTags = parseTags(tags)
  const needed = capacity.isCurrent ? capacity.resource : null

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
        if (!validSize) {
          setValidation(`Disk for files: use a whole number from 1 to ${maximumSize} GiB.`)
          return
        }
        if (!allowed || (sharesCluster && !postgresCluster)) {
          if (needsMore) setMoreOpen(true)
          setValidation('Complete the required fields and select available values.')
          return
        }
        setValidation('')
        void mutation
          .run(
            async (signal) => {
              const created = await createSeaweedFS(
                { ...api, token: origin.credential() },
                {
                  name: name.trim(),
                  resourceGroup: names.resourceGroup,
                  mode,
                  storage: { sizeGb: size, profile: names.storageProfile },
                  placement: {
                    isolationScope: names.isolationScope,
                    computeProfile: names.computeProfile,
                  },
                  ...(postgresCluster && { metadata: { postgresCluster: postgresCluster.name } }),
                  tags: chosenTags,
                },
                signal,
              )
              await origin.invalidate([
                ['seaweedfs'],
                ['resource-groups'],
                ['overview'],
                ['search'],
                ['audit-records'],
              ])
              return created
            },
            ({ seaweedFSId }) => {
              if (!origin.isCurrent()) return
              setSubmitted(true)
              navigation.openResource(
                { resourceTypeId: seaweedFSType, resourceId: seaweedFSId },
                { replace: true },
              )
            },
          )
          .catch((error: unknown) => {
            if (
              moreFields.some((field) => refusalAt(error, field)) ||
              (error instanceof ApiError && moreCodes.includes(error.code ?? ''))
            )
              setMoreOpen(true)
          })
      }}
    >
      <ClusterPauseNotice cluster={cluster} onCheck={refresh} />
      <fieldset className="create-layout__fields" disabled={mutation.busy || cluster.paused}>
        <section className="panel" aria-label="Instance">
          <h2 className="panel__title">Instance</h2>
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
                required
                value={group}
                onChange={(event) => {
                  setGroupId(event.target.value)
                  setIsolationScopeId('')
                }}
              >
                <GroupOptions groups={groups.items} selected={group} state={requirements.group} />
              </select>
              {fieldError('ResourceGroup')}
            </Field>
          </div>
        </section>
        <section className="panel" aria-label="Mode and size">
          <h2 className="panel__title">Mode</h2>
          <ChoiceCards
            label="Mode"
            value={mode}
            choices={modes}
            onChange={(choice) => {
              setMode(choice)
              setOwnCluster(true)
              setPostgresId('')
            }}
          />
          {podRefusal && <span className="field-error">{podRefusal}</span>}
          <div className="field-pair">
            <Field
              label={
                mode === 'Replicated' ? 'Disk for files per node (GiB)' : 'Disk for files (GiB)'
              }
              hint={`From 1 to ${maximumSize} GiB. The mode and the size cannot change later.`}
            >
              <input
                className="field__control"
                type="number"
                required
                min="1"
                max={maximumSize}
                step="1"
                value={size}
                onChange={(event) => setSize(Number(event.target.value))}
              />
              {fieldError('Storage.SizeGb')}
            </Field>
          </div>
        </section>
        <Disclosure
          title="More settings"
          closed={
            allowed &&
            `${more ? 'Settings' : 'Defaults'}: ${[
              ...(mode === 'Replicated'
                ? [`metadata in ${postgresCluster?.name ?? 'a PostgreSQL cluster of its own'}`]
                : []),
              `${names.isolationScope} scope`,
              `${profiles.find((item) => item.id === storageProfile)?.displayName} disks`,
              `${chosenCompute?.displayName} compute`,
              chosenTags.length === 1 ? '1 tag' : `${chosenTags.length || 'no'} tags`,
            ].join(', ')}.`
          }
          open={moreOpen}
          onToggle={setMoreOpen}
        >
          <div className="field-pair">
            {mode === 'Replicated' && (
              <Field
                label="Metadata of the files"
                hint="Names, folders and places of the files. It cannot move later."
              >
                <select
                  className="field__control"
                  value={ownCluster ? 'own' : 'existing'}
                  onChange={(event) => {
                    setOwnCluster(event.target.value === 'own')
                    setPostgresId('')
                  }}
                >
                  <option value="own">In a PostgreSQL cluster of its own (default)</option>
                  <option value="existing">In a PostgreSQL cluster that you have</option>
                </select>
              </Field>
            )}
            {sharesCluster && (
              <Field
                label="PostgreSQL cluster"
                hint="vPole creates a separate database and role there. The cluster needs synchronous replication."
                note={
                  clusterRequirement.kind === 'ready' && !postgresId ? (
                    <span className="field-missing">There is no default. Select one.</span>
                  ) : (
                    <RequirementMessage
                      state={clusterRequirement}
                      plural="PostgreSQL clusters"
                      singular="PostgreSQL cluster"
                      missing={
                        <>
                          There is no synchronously replicated PostgreSQL cluster that you may
                          change. Use a cluster of its own
                          {tenant.can(postgresPermissions.write, inAnyGroup) && (
                            <>
                              , or{' '}
                              <a
                                href={navigation.resourceHref({
                                  resourceTypeId: 'pole/postgresql',
                                  resourceId: 'create',
                                })}
                              >
                                create a database
                              </a>
                            </>
                          )}
                          .
                        </>
                      }
                    />
                  )
                }
              >
                <select
                  className="field__control"
                  required
                  value={postgresId}
                  onChange={(event) => setPostgresId(event.target.value)}
                >
                  <RequirementPlaceholder state={clusterRequirement} choose="Select a cluster" />
                  {clusters.map((item) => (
                    <option key={item.id} value={item.id}>
                      {item.name}
                    </option>
                  ))}
                </select>
                {fieldError('Metadata.PostgresCluster')}
              </Field>
            )}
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
                required
                value={storageProfile}
                onChange={(event) => setStorageId(event.target.value)}
              >
                <RequirementPlaceholder state={requirements.storage} choose="Select a profile" />
                {profiles.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}
                    {item.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {fieldError('Storage.Profile')}
            </Field>
            <Field
              label="Compute profile"
              note={note('compute', computeProfile)}
              hint="Every pod of the storage gets this much. It cannot change later."
            >
              <select
                className="field__control"
                required
                value={computeProfile}
                onChange={(event) => setComputeId(event.target.value)}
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
              {fieldError('Placement.ComputeProfile')}
            </Field>
            <Field label="Tags" hint="Separate tags with commas.">
              <input
                className="field__control"
                value={tags}
                onChange={(event) => setTags(event.target.value)}
              />
              {fieldError('Tags')}
            </Field>
          </div>
        </Disclosure>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>SeaweedFS instance</dt>
            <dd>
              {name.trim() || 'No name yet,'} in{' '}
              {groups.items.find((item) => item.id === group)?.name ?? 'no group yet'}
            </dd>
          </div>
          <div>
            <dt>Disk for files</dt>
            <dd>
              {mode === 'Replicated'
                ? `3 × ${size} GiB on three nodes, with two copies of every file`
                : `${size} GiB on one node`}
            </dd>
          </div>
          <div>
            <dt>Needed in total</dt>
            <dd aria-live="polite">
              {!validSize
                ? 'Enter a size first.'
                : needed
                  ? `${needed.storageGb} GiB of storage and ${needed.workloadInstances} pods${
                      chosenCompute
                        ? `, each with ${chosenCompute.resources.requests.cpuMillis} mCPU and ${chosenCompute.resources.requests.memoryMi} MiB`
                        : ''
                    }`
                  : capacity.error
                    ? 'Unknown'
                    : 'Calculating…'}
              <p className="field__hint">
                This counts for the quotas of the tenant. It is more than the disk for files,
                because the storage also keeps metadata and runs in several parts.
              </p>
            </dd>
          </div>
        </dl>
        {capacity.error && (
          <Notice tone="error">
            The needed capacity could not be calculated.{' '}
            <Button onClick={() => void capacity.refresh()}>Try again</Button>
          </Notice>
        )}
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && (
          <Notice tone="error">
            {quotaRefusal(mutation.error, ['SeaweedFSServiceCount']) || mutation.error.message}
          </Notice>
        )}
        <MissingRequirements fields={required} />
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={
              mutation.busy ||
              cluster.paused ||
              blocked ||
              isBlocking(clusterRequirement) ||
              // The reader sees what the instance needs before it is created.
              (validSize && !needed)
            }
          >
            {mutation.busy ? 'Creating…' : 'Create SeaweedFS'}
          </Button>
          {rereadable && (
            <Button
              onClick={() => {
                refresh()
                if (sharesCluster) void candidates.refresh()
              }}
            >
              Refresh choices
            </Button>
          )}
          <a className="button" href={navigation.href('seaweedfs')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
