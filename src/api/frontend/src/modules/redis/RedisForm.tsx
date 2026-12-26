// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { createRedisService, validationMessage } from '../../api'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useCluster } from '../../data/useCluster'
import { isBlocking } from '../../data/requirements'
import { useResourceChoices } from '../../data/useResourceChoices'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { GroupOptions } from '../../ui/GroupOptions'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import {
  MissingRequirements,
  RequirementNote,
  RequirementPlaceholder,
  type RequirementName,
} from '../../ui/Requirement'
import type { WorkspaceActions } from '../../ui/ResourceWorkspace'
import { parseRedisTags, redisType, type RedisSection } from './workspaceState'
import { redisPermissions } from './permissions'

export function NewRedisView({
  actions,
  active,
}: {
  actions: WorkspaceActions<RedisSection>
  active: boolean
}) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const scopeKey = `${origin.identity}:create-redis`
  const [name, setName] = useState('')
  const [tags, setTags] = useState('')
  const [groupId, setGroupId] = useState('')
  const [scopeId, setScopeId] = useState('')
  const [computeId, setComputeId] = useState('')
  const [storageId, setStorageId] = useState('')
  const {
    requirements,
    groupsWithoutPermission,
    blocked,
    refresh,
    groups,
    scopes,
    compute,
    group,
    isolation,
    computeProfile,
    storageProfile,
    profiles,
    names,
    allowed,
  } = useResourceChoices(
    api,
    redisType,
    redisPermissions.write,
    {
      groupId,
      isolationScopeId: scopeId,
      computeProfileId: computeId,
      storageProfileId: storageId,
    },
    active,
  )
  const [size, setSize] = useState(1)
  const [submitted, setSubmitted] = useState(false)
  const [validation, setValidation] = useState('')
  const cluster = useCluster(active)
  const mutation = useScopedMutation(scopeKey)
  const dirty =
    !submitted &&
    Boolean(name || tags || groupId || scopeId || computeId || storageId || size !== 1)
  const onDirty = actions.dirty
  useUnsavedChanges(dirty, 'New Redis service')
  useEffect(() => {
    onDirty('create', dirty)
    return () => onDirty('create', false)
  }, [dirty, onDirty])
  const resetPlacement = () => {
    setComputeId('')
    setStorageId('')
  }
  // The form does not ask for the cluster, so the first choice that needs it says why there is none.
  const clusterMissing = isBlocking(requirements.target)
  const storageRequirement = clusterMissing ? requirements.target : requirements.storage
  const note = (name: RequirementName) => (
    <RequirementNote
      name={name}
      state={requirements[name]}
      resource="Redis"
      groupsWithoutPermission={groupsWithoutPermission}
    />
  )
  const error = (field: string) => validationMessage(mutation.error, field)
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Redis</p>
          <h1>Create Redis service</h1>
          <p>One persistent Redis instance.</p>
        </div>
      </header>
      <ClusterPauseNotice cluster={cluster} onCheck={refresh} />
      <form
        className="database-form"
        onSubmit={(event) => {
          event.preventDefault()
          if (mutation.busy || cluster.paused) return
          if (
            !allowed ||
            !isResourceName(name.trim()) ||
            !Number.isInteger(size) ||
            size < 1 ||
            size > 1000
          ) {
            setValidation(
              `Name: ${resourceNameRule} Use 1–1000 GiB of storage and select available placement and profiles.`,
            )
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
                    tags: parseRedisTags(tags),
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
              (created) => {
                if (!origin.isCurrent()) return
                setSubmitted(true)
                actions.created(created.redisId, name.trim())
              },
            )
            .catch(() => {})
        }}
      >
        <RequiredFieldsNote />
        <fieldset disabled={mutation.busy || cluster.paused}>
          <div className="form-grid">
            <Field label="Name" hint={resourceNameRule}>
              <input
                className="field__control"
                required
                maxLength={resourceNameMaximumLength}
                pattern={resourceNamePattern}
                value={name}
                onChange={(event) => setName(event.target.value)}
              />
              {error('Name') && <span className="field-error">{error('Name')}</span>}
            </Field>
            <Field label="Resource group" note={note('group')}>
              <select
                className="field__control"
                required
                value={group}
                onChange={(event) => {
                  setGroupId(event.target.value)
                  setScopeId('')
                  resetPlacement()
                }}
              >
                <GroupOptions groups={groups.items} selected={group} state={requirements.group} />
              </select>
              {error('ResourceGroup') && (
                <span className="field-error">{error('ResourceGroup')}</span>
              )}
            </Field>
            <Field
              label="Isolation scope"
              note={note('isolation')}
              hint="Resources in the same scope share a runtime boundary."
            >
              <select
                className="field__control"
                required
                value={isolation}
                onChange={(event) => {
                  setScopeId(event.target.value)
                  resetPlacement()
                }}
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
              {error('Placement.IsolationScope') && (
                <span className="field-error">{error('Placement.IsolationScope')}</span>
              )}
            </Field>
            <Field label="Storage (GiB)">
              <input
                className="field__control"
                type="number"
                required
                min="1"
                max="1000"
                step="1"
                value={size}
                onChange={(event) => setSize(Number(event.target.value))}
              />
              {error('Storage.SizeGb') && (
                <span className="field-error">{error('Storage.SizeGb')}</span>
              )}
            </Field>
            <Field label="Storage profile" note={note(clusterMissing ? 'target' : 'storage')}>
              <select
                className="field__control"
                required
                value={storageProfile}
                onChange={(event) => setStorageId(event.target.value)}
              >
                <RequirementPlaceholder
                  state={storageRequirement}
                  choose="Select a profile"
                  waiting="Select a scope first"
                />
                {profiles.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}
                    {item.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {error('Storage.Profile') && (
                <span className="field-error">{error('Storage.Profile')}</span>
              )}
            </Field>
            <Field label="Compute profile" note={note('compute')}>
              <select
                className="field__control"
                required
                value={computeProfile}
                onChange={(event) => setComputeId(event.target.value)}
              >
                <RequirementPlaceholder
                  state={requirements.compute}
                  choose="Select a profile"
                  waiting="Select a scope first"
                />
                {compute.resource?.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}
                    {item.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {error('Placement.ComputeProfile') && (
                <span className="field-error">{error('Placement.ComputeProfile')}</span>
              )}
            </Field>
            <Field label="Tags" hint="Separate tags with commas.">
              <input
                className="field__control"
                value={tags}
                onChange={(event) => setTags(event.target.value)}
              />
            </Field>
          </div>
        </fieldset>
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <MissingRequirements
          fields={[
            ['Resource group', requirements.group],
            ['Isolation scope', requirements.isolation],
            ['Storage profile', storageRequirement],
            ['Compute profile', requirements.compute],
          ]}
        />
        <div className="row-actions">
          <Button
            type="submit"
            variant="primary"
            disabled={mutation.busy || blocked || cluster.paused}
          >
            {mutation.busy ? 'Creating…' : 'Create Redis'}
          </Button>
          <Button onClick={refresh}>Refresh choices</Button>
        </div>
      </form>
    </section>
  )
}
