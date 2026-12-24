// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { createPostgresCluster, fetchPostgresCapabilities, validationMessage } from '../../api'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useResourceChoices } from '../../data/useResourceChoices'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { GroupOptions } from '../../ui/GroupOptions'
import { CreatePage } from '../../ui/ResourcePage'
import type { PostgresReplicationMode } from './types'
import { postgresReplicationLabels } from './configurationModel'
import { postgresPermissions } from './permissions'
import { postgresList, postgresType } from './pages'

export function NewPostgresPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: postgresList, href: navigation.href('postgres') }}
      title="New PostgreSQL database"
      description="CloudNativePG manages replication and password rotation. The target needs a configured PostgreSQL operator."
      permission={postgresPermissions.write}
    >
      <NewPostgresForm />
    </CreatePage>
  )
}

function NewPostgresForm() {
  const { api, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const scopeKey = `${origin.identity}:create-postgres`
  const capabilities = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'capabilities'],
    load: (signal) =>
      fetchPostgresCapabilities(api.baseUrl, origin.credential(), api.tenantId, signal),
  })
  const [name, setName] = useState('')
  const [groupId, setGroupId] = useState('')
  const [isolationScopeId, setIsolationScopeId] = useState('')
  const [targetId, setTargetId] = useState('')
  const [computeId, setComputeId] = useState('')
  const [storageId, setStorageId] = useState('')
  const {
    groups,
    scopes,
    targets,
    storage,
    compute,
    group,
    isolation,
    target,
    computeProfile,
    storageProfile,
    profiles: storageProfiles,
    allowed: choicesReady,
  } = useResourceChoices(api, postgresType, postgresPermissions.write, {
    groupId,
    isolationScopeId,
    deploymentTargetId: targetId,
    computeProfileId: computeId,
    storageProfileId: storageId,
  })
  const [version, setVersion] = useState<number | null>(null)
  const selectedVersion = version ?? capabilities.resource?.to ?? 0
  const [instances, setInstances] = useState(1)
  const [replicationMode, setReplicationMode] = useState<PostgresReplicationMode>('Asynchronous')
  const [size, setSize] = useState(1)
  const [password, setPassword] = useState('')
  const [validation, setValidation] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const mutation = useScopedMutation(scopeKey)
  const dirty =
    !submitted &&
    Boolean(
      name ||
      password ||
      groupId ||
      isolationScopeId ||
      targetId ||
      computeId ||
      storageId ||
      version ||
      instances !== 1 ||
      replicationMode !== 'Asynchronous' ||
      size !== 1,
    )
  useUnsavedChanges(dirty, 'New PostgreSQL database')
  const fieldError = (field: string) => validationMessage(mutation.error, field)
  const allowed = hasHealthyCurrentQueryData(capabilities) && choicesReady
  const versions = capabilities.resource
    ? Array.from(
        { length: Math.max(0, capabilities.resource.to - capabilities.resource.from + 1) },
        (_, index) => capabilities.resource!.from + index,
      )
    : []
  return (
    <section className="panel">
      <form
        className="database-form"
        onSubmit={(event) => {
          event.preventDefault()
          if (mutation.busy) return
          if (
            !allowed ||
            !name.trim() ||
            !password ||
            !Number.isInteger(size) ||
            size < 1 ||
            !Number.isInteger(instances) ||
            instances < 1 ||
            (replicationMode === 'SynchronousHa' && instances < 3)
          ) {
            setValidation('Complete required fields and select available placement and profiles.')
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
                    resourceGroupId: group,
                    version: selectedVersion,
                    instances,
                    replicationMode,
                    storage: size,
                    storageProfileId: storageProfile,
                    computeProfileId: computeProfile,
                    password,
                    placement: { isolationScopeId: isolation, deploymentTargetId: target },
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
                setPassword('')
                setSubmitted(true)
                navigation.openResource(
                  { resourceTypeId: postgresType, resourceId: cluster.id },
                  { replace: true },
                )
              },
            )
            .catch(() => {})
        }}
      >
        <RequiredFieldsNote />
        <fieldset disabled={mutation.busy}>
          <div className="form-grid">
            <Field label="Name">
              <input
                className="field__control"
                value={name}
                onChange={(event) => setName(event.target.value)}
                required
                aria-invalid={Boolean(fieldError('Name'))}
              />
              {fieldError('Name') && <span className="field-error">{fieldError('Name')}</span>}
            </Field>
            <Field label="Resource group">
              <select
                className="field__control"
                value={group}
                onChange={(event) => {
                  setGroupId(event.target.value)
                  setIsolationScopeId('')
                  setTargetId('')
                  setComputeId('')
                  setStorageId('')
                }}
                required
              >
                <GroupOptions groups={groups.items} selected={group} />
              </select>
              {fieldError('GroupId') && (
                <span className="field-error">{fieldError('GroupId')}</span>
              )}
            </Field>
            <Field
              label="Isolation scope"
              required
              hint="Resources in the same scope share a runtime boundary."
            >
              <select
                className="field__control"
                value={isolation}
                onChange={(event) => {
                  setIsolationScopeId(event.target.value)
                  setTargetId('')
                  setComputeId('')
                  setStorageId('')
                }}
              >
                {!scopes.items.length && <option value="">No available scopes</option>}
                {scopes.items
                  .filter((scope) => scope.lifecycle === 'active')
                  .map((scope) => (
                    <option key={scope.id} value={scope.id}>
                      {scope.name}
                      {scope.isDefault ? ' (default)' : ''}
                    </option>
                  ))}
              </select>
              {fieldError('Placement.IsolationScopeId') && (
                <span className="field-error">{fieldError('Placement.IsolationScopeId')}</span>
              )}
            </Field>
            <Field label="Deployment target">
              <select
                className="field__control"
                value={target}
                onChange={(event) => {
                  setTargetId(event.target.value)
                  setComputeId('')
                  setStorageId('')
                }}
                required
              >
                <option value="">Select a target</option>
                {targets.resource?.map((target) => (
                  <option key={target.id} value={target.id}>
                    {target.displayName}
                  </option>
                ))}
              </select>
              {fieldError('Placement.DeploymentTargetId') && (
                <span className="field-error">{fieldError('Placement.DeploymentTargetId')}</span>
              )}
            </Field>
            <Field label="Version">
              <select
                className="field__control"
                value={selectedVersion}
                onChange={(event) => setVersion(Number(event.target.value))}
              >
                {versions.map((version) => (
                  <option key={version} value={version}>
                    PostgreSQL {version}
                  </option>
                ))}
              </select>
              {fieldError('Version') && (
                <span className="field-error">{fieldError('Version')}</span>
              )}
            </Field>
            <Field
              label="Replication mode"
              hint="Synchronous HA requires at least three instances on separate worker hosts and waits for a standby before acknowledging writes."
            >
              <select
                className="field__control"
                value={replicationMode}
                onChange={(event) =>
                  setReplicationMode(event.target.value as PostgresReplicationMode)
                }
              >
                {Object.entries(postgresReplicationLabels).map(([value, label]) => (
                  <option key={value} value={value}>
                    {label}
                  </option>
                ))}
              </select>
            </Field>
            <Field label="Instances" required>
              <input
                className="field__control"
                type="number"
                min="1"
                step="1"
                value={instances}
                onChange={(event) => setInstances(Number(event.target.value))}
              />
              {fieldError('Instances') && (
                <span className="field-error">{fieldError('Instances')}</span>
              )}
            </Field>
            <Field label="Storage per instance (GiB)" required>
              <input
                className="field__control"
                type="number"
                min="1"
                step="1"
                value={size}
                onChange={(event) => setSize(Number(event.target.value))}
              />
              {fieldError('Storage') && (
                <span className="field-error">{fieldError('Storage')}</span>
              )}
            </Field>
            <Field label="Storage profile">
              <select
                className="field__control"
                value={storageProfile}
                onChange={(event) => setStorageId(event.target.value)}
                required
              >
                <option value="">Select a profile</option>
                {storageProfiles.map((profile) => (
                  <option key={profile.id} value={profile.id}>
                    {profile.displayName}
                    {profile.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {fieldError('StorageProfileId') && (
                <span className="field-error">{fieldError('StorageProfileId')}</span>
              )}
            </Field>
            <Field label="Compute profile">
              <select
                className="field__control"
                value={computeProfile}
                onChange={(event) => setComputeId(event.target.value)}
                required
              >
                <option value="">Select a profile</option>
                {compute.resource?.map((profile) => (
                  <option key={profile.id} value={profile.id}>
                    {profile.displayName}
                    {profile.isDefault ? ' (default)' : ''}
                  </option>
                ))}
              </select>
              {fieldError('ComputeProfileId') && (
                <span className="field-error">{fieldError('ComputeProfileId')}</span>
              )}
            </Field>
          </div>
        </fieldset>
        <fieldset disabled={mutation.busy}>
          <legend>Initial credentials</legend>
          <p className="field__hint">
            The password stays only in this form. Leaving the page clears it.
          </p>
          <div className="form-grid">
            <p>Administrator · postgres</p>
            <Field label="Database password">
              <input
                className="field__control"
                type="password"
                autoComplete="new-password"
                value={password}
                onChange={(event) => setPassword(event.target.value)}
                required
              />
              {fieldError('Password') && (
                <span className="field-error">{fieldError('Password')}</span>
              )}
            </Field>
          </div>
        </fieldset>
        {[
          groups.error,
          capabilities.error,
          scopes.error,
          targets.error,
          storage.error,
          compute.error,
        ]
          .filter(Boolean)
          .map((error, index) => (
            <Notice key={index} tone="error">
              {error}
            </Notice>
          ))}
        {!allowed && (
          <Notice>
            Select an available group, isolation scope, deployment target, storage profile and
            compute profile to continue. If choices are missing, ask a platform administrator to
            prepare them.
          </Notice>
        )}
        {validation && <Notice tone="error">{validation}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <div className="row-actions">
          <Button variant="primary" type="submit" disabled={mutation.busy || !allowed}>
            {mutation.busy ? 'Creating…' : 'Create PostgreSQL'}
          </Button>
          <Button
            onClick={() => {
              void groups.refresh()
              void capabilities.refresh()
              void storage.refresh()
              scopes.retry()
              void targets.refresh()
              void compute.refresh()
            }}
          >
            Refresh choices
          </Button>
          <a className="button" href={navigation.href('postgres')}>
            Cancel
          </a>
        </div>
      </form>
    </section>
  )
}
