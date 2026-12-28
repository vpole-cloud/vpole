// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { createRedisService, validationMessage } from '../../api'
import { quotaRefusal } from '../../data/quotaRefusal'
import type { Requirement } from '../../data/requirements'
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
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { GroupOptions } from '../../ui/GroupOptions'
import {
  MissingRequirements,
  RequirementNote,
  RequirementPlaceholder,
  type RequirementName,
} from '../../ui/Requirement'
import { CreatePage } from '../../ui/ResourcePage'
import { redisList, redisType } from './pages'
import { redisPermissions } from './permissions'

/** The fields under "More settings", as the API names them in its errors. */
const moreFields = ['Placement.IsolationScope', 'Storage.Profile', 'Tags']
const maximumSize = 1000

export function NewRedisPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: redisList, href: navigation.href('redis') }}
      title="New Redis service"
      description="One Redis instance with its own disk."
      permission={redisPermissions.write}
    >
      <NewRedisForm />
    </CreatePage>
  )
}

function NewRedisForm() {
  const { api, navigation } = useAppServices()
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
  } = useResourceChoices(api, redisType, redisPermissions.write, {
    groupId,
    isolationScopeId,
    computeProfileId: computeId,
    storageProfileId: storageId,
  })
  const mutation = useScopedMutation(`${origin.identity}:create-redis`)
  const more = Boolean(isolationScopeId || storageId || tags)
  useUnsavedChanges(
    !submitted && Boolean(name || groupId || computeId || more || size !== 1),
    'New Redis service',
  )

  // "More settings" opens when something in it needs the user: a choice without a default or a refusal.
  const undecided = (state: Requirement, chosen: string) =>
    ['missing', 'failed', 'gone'].includes(state.kind) || (state.kind === 'ready' && !chosen)
  const needsMore =
    undecided(requirements.isolation, isolation) || undecided(requirements.storage, storageProfile)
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
  const note = (field: RequirementName, chosen: string) =>
    requirements[field].kind === 'ready' && !chosen ? (
      <span className="field-missing">There is no default. Select one.</span>
    ) : (
      <RequirementNote
        name={field}
        state={requirements[field]}
        resource="Redis"
        groupsWithoutPermission={groupsWithoutPermission}
      />
    )
  const required: [label: string, state: Requirement][] = [
    ['Resource group', requirements.group],
    ['Isolation scope', requirements.isolation],
    ['Storage profile', requirements.storage],
    ['Compute profile', requirements.compute],
  ]
  // A refusal can mean that a choice is gone. Without a realtime connection nothing else rereads them.
  const rereadable =
    Boolean(mutation.error) ||
    required.some(([, { kind }]) => kind === 'failed' || kind === 'missing')
  const chosenCompute = compute.resource?.find((item) => item.id === computeProfile)
  const chosenTags = parseTags(tags)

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
        if (!Number.isInteger(size) || size < 1 || size > maximumSize) {
          setValidation(`Storage: use a whole number from 1 to ${maximumSize} GiB.`)
          return
        }
        if (!allowed) {
          if (needsMore) setMoreOpen(true)
          setValidation('Complete the required fields and select available values.')
          return
        }
        setValidation('')
        void mutation
          .run(
            async (signal) => {
              const created = await createRedisService(
                api.baseUrl,
                {
                  name: name.trim(),
                  resourceGroup: names.resourceGroup,
                  placement: {
                    isolationScope: names.isolationScope,
                    computeProfile: names.computeProfile,
                  },
                  storage: { sizeGb: size, profile: names.storageProfile },
                  tags: chosenTags,
                },
                origin.credential(),
                api.tenantId,
                signal,
              )
              await origin.invalidate([
                ['redis'],
                ['resource-groups'],
                ['overview'],
                ['search'],
                ['audit-records'],
              ])
              return created
            },
            ({ redisId }) => {
              if (!origin.isCurrent()) return
              setSubmitted(true)
              navigation.openResource(
                { resourceTypeId: redisType, resourceId: redisId },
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
        <section className="panel" aria-label="Redis service">
          <h2 className="panel__title">Redis service</h2>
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
            <Field
              label="Storage (GiB)"
              hint={`From 1 to ${maximumSize} GiB. It cannot change later. Redis does not write every change to the disk at once, so a crash can lose the latest ones.`}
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
              {fieldError('Storage.SizeGb', ['StorageGb'])}
            </Field>
            <Field
              label="Compute profile"
              note={note('compute', computeProfile)}
              hint="Redis keeps all its data in memory. The profile can change later, with a restart."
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
              {fieldError('Placement.ComputeProfile', computeQuotas)}
            </Field>
          </div>
        </section>
        <Disclosure
          title="More settings"
          closed={
            allowed &&
            `${more ? 'Settings' : 'Defaults'}: ${[
              `${names.isolationScope} scope`,
              profiles.find((item) => item.id === storageProfile)?.displayName,
              chosenTags.length === 1 ? '1 tag' : `${chosenTags.length || 'no'} tags`,
            ].join(', ')}.`
          }
          open={moreOpen}
          onToggle={setMoreOpen}
        >
          <div className="field-pair">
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
            <dt>Redis service</dt>
            <dd>
              {name.trim() || 'No name yet,'} in{' '}
              {groups.items.find((item) => item.id === group)?.name ?? 'no group yet'}
            </dd>
          </div>
          <div>
            <dt>Size</dt>
            <dd>
              1 instance with {size} GiB of storage
              {chosenCompute && ` and ${chosenCompute.resources.requests.memoryMi} MiB of memory`}
            </dd>
          </div>
        </dl>
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && (
          <Notice tone="error">
            {quotaRefusal(mutation.error, ['RedisServiceCount']) || mutation.error.message}
          </Notice>
        )}
        <MissingRequirements fields={required} />
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={mutation.busy || cluster.paused || blocked}
          >
            {mutation.busy ? 'Creating…' : 'Create Redis'}
          </Button>
          {rereadable && <Button onClick={refresh}>Refresh choices</Button>}
          <a className="button" href={navigation.href('redis')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
