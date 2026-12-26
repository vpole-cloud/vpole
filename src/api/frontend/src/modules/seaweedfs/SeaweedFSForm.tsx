// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import {
  createSeaweedFS,
  getSeaweedFSCapacity,
  fetchPostgresManagedDatabaseCandidates,
  validationMessage,
} from '../../api'
import {
  isResourceName,
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { isBlocking, requirement, type Requirement } from '../../data/requirements'
import { useCluster } from '../../data/useCluster'
import { useResourceChoices } from '../../data/useResourceChoices'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { inAnyGroup } from '../../shell/permissions'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { GroupOptions } from '../../ui/GroupOptions'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import {
  MissingRequirements,
  RequirementMessage,
  RequirementNote,
  RequirementPlaceholder,
  type RequirementName,
} from '../../ui/Requirement'
import type { WorkspaceActions } from '../../ui/ResourceWorkspace'
import { seaweedFSType, type SeaweedFSMode } from './types'
import type { SeaweedFSSection } from './SeaweedFSView'
import { postgresPermissions } from '../postgres/permissions'
import { seaweedFSPermissions } from './permissions'

export function NewSeaweedFSView({
  actions,
  active,
}: {
  actions: WorkspaceActions<SeaweedFSSection>
  active: boolean
}) {
  const { api, navigation, tenant } = useAppServices()
  const origin = useProviderInvalidation(api)
  const scopeKey = `${origin.identity}:create-seaweedfs`
  const [name, setName] = useState('')
  const [tags, setTags] = useState('')
  const [groupId, setGroupId] = useState('')
  const [scopeId, setScopeId] = useState('')
  const [targetId, setTargetId] = useState('')
  const [computeId, setComputeId] = useState('')
  const [storageId, setStorageId] = useState('')
  const {
    requirements,
    groupsWithoutPermission,
    blocked,
    refresh,
    groups,
    scopes,
    targets,
    compute,
    group,
    isolation,
    target,
    computeProfile,
    storageProfile,
    profiles,
    names,
    allowed,
  } = useResourceChoices(
    api,
    seaweedFSType,
    seaweedFSPermissions.write,
    {
      groupId,
      isolationScopeId: scopeId,
      deploymentTargetId: targetId,
      computeProfileId: computeId,
      storageProfileId: storageId,
    },
    active,
  )
  const [size, setSize] = useState(1)
  const [mode, setMode] = useState<SeaweedFSMode>('SingleNode')
  const [metadataChoice, setMetadataChoice] = useState('dedicated')
  const [postgresId, setPostgresId] = useState('')
  const usesExistingPostgres = mode === 'Replicated' && metadataChoice === 'existing'
  const candidates = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'metadata-candidates', target],
    enabled: active && usesExistingPostgres && Boolean(api.tenantId && target),
    load: (signal) =>
      fetchPostgresManagedDatabaseCandidates(
        api.baseUrl,
        target,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  // Pole adds a database to the chosen cluster, which changes it in its own group.
  const postgresClusters = (candidates.resource ?? []).filter((item) =>
    tenant.can(postgresPermissions.write, { resourceGroupId: item.resourceGroupId }),
  )
  const postgresRequirement: Requirement = !usesExistingPostgres
    ? { kind: 'ready' }
    : requirements.target.kind === 'ready' && target
      ? requirement(candidates, postgresClusters, postgresId)
      : { kind: 'waiting' }
  const postgresCluster = candidates.isCurrent
    ? postgresClusters.find((item) => item.id === postgresId && item.deploymentTargetId === target)
    : undefined
  const capacity = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'capacity', mode, size, usesExistingPostgres],
    active,
    enabled: Boolean(api.tenantId) && Number.isInteger(size) && size > 0 && size <= 16384,
    load: (signal) =>
      getSeaweedFSCapacity(
        { ...api, token: origin.credential() },
        mode,
        size,
        usesExistingPostgres,
        signal,
      ),
  })
  const [submitted, setSubmitted] = useState(false)
  const [validation, setValidation] = useState('')
  const cluster = useCluster(active)
  const mutation = useScopedMutation(scopeKey)
  const dirty =
    !submitted &&
    Boolean(
      name ||
      tags ||
      groupId ||
      scopeId ||
      targetId ||
      computeId ||
      storageId ||
      size !== 1 ||
      mode !== 'SingleNode',
    )
  const onDirty = actions.dirty
  useUnsavedChanges(dirty, 'New storage')
  useEffect(() => {
    onDirty('create', dirty)
    return () => onDirty('create', false)
  }, [dirty, onDirty])
  const resetTarget = () => {
    setPostgresId('')
    setTargetId('')
    setComputeId('')
    setStorageId('')
  }
  const note = (name: RequirementName) => (
    <RequirementNote
      name={name}
      state={requirements[name]}
      resource="SeaweedFS"
      target={targets.resource?.find((item) => item.id === target)?.displayName}
      groupsWithoutPermission={groupsWithoutPermission}
    />
  )
  const error = (field: string) => validationMessage(mutation.error, field)
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">SeaweedFS</p>
          <h1>Create SeaweedFS instance</h1>
        </div>
      </header>
      <ClusterPauseNotice cluster={cluster} onCheck={refresh} />
      <form
        className="database-form"
        onSubmit={(event) => {
          event.preventDefault()
          if (mutation.busy || cluster.paused) return
          if (
            !capacity.isCurrent ||
            !allowed ||
            (usesExistingPostgres && !postgresCluster) ||
            !isResourceName(name.trim()) ||
            !Number.isInteger(size) ||
            size < 1 ||
            size > 16384
          ) {
            setValidation(
              `Name: ${resourceNameRule} Use 1–16384 GiB of storage and select available placement and profiles.`,
            )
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
                    tags: [
                      ...new Set(
                        tags
                          .split(',')
                          .map((tag) => tag.trim())
                          .filter(Boolean),
                      ),
                    ],
                    mode,
                    storage: { sizeGb: size, profile: names.storageProfile },
                    placement: {
                      isolationScope: names.isolationScope,
                      deploymentTarget: names.deploymentTarget,
                      computeProfile: names.computeProfile,
                    },
                    ...(postgresCluster
                      ? { metadata: { postgresCluster: postgresCluster.name } }
                      : {}),
                  },
                  signal,
                )
                return created
              },
              (created) => {
                if (!origin.isCurrent()) return
                setSubmitted(true)
                actions.created(created.seaweedFSId, name.trim())
                void origin.invalidate([
                  ['seaweedfs'],
                  ['resource-groups'],
                  ['overview'],
                  ['search'],
                ])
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
                  resetTarget()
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
                  resetTarget()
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
            <Field label="Deployment target" note={note('target')}>
              <select
                className="field__control"
                required
                value={target}
                onChange={(event) => {
                  setPostgresId('')
                  setTargetId(event.target.value)
                  setComputeId('')
                  setStorageId('')
                }}
              >
                <RequirementPlaceholder
                  state={requirements.target}
                  choose="Select a target"
                  waiting="Select a scope first"
                />
                {targets.resource?.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.displayName}
                  </option>
                ))}
              </select>
              {error('Placement.DeploymentTarget') && (
                <span className="field-error">{error('Placement.DeploymentTarget')}</span>
              )}
            </Field>
            <Field label="Deployment mode">
              <select
                className="field__control"
                value={mode}
                onChange={(event) => {
                  setPostgresId('')
                  setMetadataChoice('dedicated')
                  setMode(event.target.value === 'Replicated' ? 'Replicated' : 'SingleNode')
                }}
              >
                <option value="SingleNode">Single node</option>
                <option value="Replicated">Replicated on three nodes</option>
              </select>
            </Field>
            {mode === 'Replicated' && (
              <Field label="Filer metadata storage">
                <select
                  className="field__control"
                  value={metadataChoice}
                  onChange={(event) => {
                    setMetadataChoice(event.target.value)
                    setPostgresId('')
                  }}
                >
                  <option value="dedicated">Create a dedicated CNPG cluster</option>
                  <option value="existing">Use an existing PostgreSQL cluster</option>
                </select>
              </Field>
            )}
            {usesExistingPostgres && (
              <Field
                label="PostgreSQL cluster"
                hint="vPole creates a separate database and role on a synchronously replicated cluster in this target."
                note={
                  <RequirementMessage
                    state={postgresRequirement}
                    plural="PostgreSQL clusters"
                    singular="PostgreSQL cluster"
                    missing={
                      <>
                        This target has no synchronously replicated PostgreSQL cluster that you may
                        change. Use a dedicated cluster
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
                }
              >
                <select
                  className="field__control"
                  required
                  value={postgresId}
                  onChange={(event) => setPostgresId(event.target.value)}
                >
                  <RequirementPlaceholder state={postgresRequirement} choose="Select a cluster" />
                  {postgresClusters.map((item) => (
                    <option key={item.id} value={item.id}>
                      {item.name}
                    </option>
                  ))}
                </select>
                {error('Metadata.PostgresCluster') && (
                  <span className="field-error">{error('Metadata.PostgresCluster')}</span>
                )}
              </Field>
            )}
            <Field label="Data disk per volume server (GiB)">
              <input
                className="field__control"
                type="number"
                required
                min="1"
                max="16384"
                step="1"
                value={size}
                onChange={(event) => setSize(Number(event.target.value))}
              />
              {error('Storage.SizeGb') && (
                <span className="field-error">{error('Storage.SizeGb')}</span>
              )}
            </Field>
            <Field label="Storage profile" note={note('storage')}>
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
                <RequirementPlaceholder state={requirements.compute} choose="Select a profile" />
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
        {capacity.isCurrent && capacity.resource && (
          <p>
            {capacity.resource.storageGb} GiB of storage and {capacity.resource.workloadInstances}{' '}
            workload pods requested.
          </p>
        )}
        {capacity.error && <Notice tone="error">Unable to calculate required capacity.</Notice>}
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <MissingRequirements
          fields={[
            ['Resource group', requirements.group],
            ['Isolation scope', requirements.isolation],
            ['Deployment target', requirements.target],
            ['PostgreSQL cluster', postgresRequirement],
            ['Storage profile', requirements.storage],
            ['Compute profile', requirements.compute],
          ]}
        />
        <div className="row-actions">
          <Button
            type="submit"
            variant="primary"
            disabled={
              mutation.busy ||
              cluster.paused ||
              blocked ||
              isBlocking(postgresRequirement) ||
              !capacity.isCurrent
            }
          >
            {mutation.busy ? 'Creating…' : 'Create SeaweedFS'}
          </Button>
          <Button
            onClick={() => {
              refresh()
              if (usesExistingPostgres) void candidates.refresh()
            }}
          >
            Refresh choices
          </Button>
        </div>
      </form>
    </section>
  )
}
