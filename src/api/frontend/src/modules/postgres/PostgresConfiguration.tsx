// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { ApiError, fetchAvailableComputeProfiles, updatePostgresCluster } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { computeQuotas, fieldRefusal } from '../../data/fieldRefusal'
import { eligibilityKeys } from '../../data/queryKeys'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { PostgresCluster } from '../../types'
import { Button, ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import {
  acceptedPostgresChanges,
  isPostgresDirty,
  postgresChanges,
  postgresConfiguration,
  postgresReplicationLabels,
  reapplyPostgresChanges,
} from './configurationModel'
import { postgresType } from './pages'

export function PostgresConfiguration({
  cluster,
  active,
  onDirtyChange,
  onSaved,
  onRefresh,
}: {
  cluster: PostgresCluster
  active: boolean
  onDirtyChange: (dirty: boolean) => void
  onSaved: () => Promise<void>
  onRefresh: () => Promise<PostgresCluster | null>
}) {
  const { api, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const scopeKey = `${origin.identity}:${cluster.id}`
  const compute = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.compute(postgresType),
    active,
    realtime: [
      ...groupInterests(api.tenantId, cluster.resourceGroupId),
      { topic: 'compute-eligibility', tenantId: api.tenantId },
    ],
    resourceGroupId: cluster.resourceGroupId,
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        postgresType,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const [configuration, setConfiguration] = useState(() => postgresConfiguration(cluster))
  const { instances, storage, computeProfileId, replicationMode } = configuration.draft
  const dirty = isPostgresDirty(configuration)
  if (!dirty && configuration.baseline.revision !== cluster.revision)
    setConfiguration(postgresConfiguration(cluster))
  useUnsavedChanges(dirty, cluster.name)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [onDirtyChange, dirty])
  const mutation = useScopedMutation(scopeKey)
  const [discarding, setDiscarding] = useState(false)
  const [reapplying, setReapplying] = useState(false)
  const [validation, setValidation] = useState('')
  const instancesError = fieldRefusal(mutation.error, 'Instances', ['WorkloadInstances'], 'change')
  const storageError = fieldRefusal(mutation.error, 'StorageSizeGb', ['StorageGb'], 'change')
  // More instances alone need more disks, and then the refusal is about a size that nobody changed. The sentence goes
  // away with the numbers that it is about.
  const refusal = mutation.error instanceof ApiError ? mutation.error.quota : undefined
  const newInstances = instances - cluster.spec.instances
  const refusedDisks =
    refusal?.key === 'StorageGb' &&
    newInstances > 0 &&
    storage === cluster.spec.storage &&
    refusal.requested === newInstances * storage
      ? `Each new instance needs its own disk of ${storage} GiB.`
      : ''
  const computeError = fieldRefusal(
    mutation.error,
    'Placement.ComputeProfile',
    computeQuotas,
    'change',
  )
  const conflict =
    dirty && (configuration.baseline.revision !== cluster.revision || isOutdated(mutation.error))
  const awaitingRefresh =
    configuration.accepted && configuration.baseline.revision === cluster.revision
  const change = (
    field: 'instances' | 'storage' | 'computeProfileId' | 'replicationMode',
    value: number | string,
  ) => setConfiguration((current) => ({ ...current, draft: { ...current.draft, [field]: value } }))
  const changes = postgresChanges(configuration)
  return (
    <section className="panel">
      <h2 className="panel__title">Database configuration</h2>
      <p className="field__hint">
        Name, PostgreSQL version, group and storage profile are fixed after creation.{' '}
        Operator-managed storage can grow; shrinking is rejected.
      </p>
      {conflict && (
        <Notice tone="error">
          The server configuration changed since revision {configuration.baseline.revision}. Your
          draft is preserved. Review the current configuration before saving.
          <dl className="web-service-facts">
            <div>
              <dt>Current server revision</dt>
              <dd>{cluster.revision}</dd>
            </div>
            <div>
              <dt>Instances: server / draft</dt>
              <dd>
                {cluster.spec.instances} / {instances}
              </dd>
            </div>
            <div>
              <dt>Replication mode: server / draft</dt>
              <dd>
                {postgresReplicationLabels[cluster.spec.replicationMode]} /{' '}
                {postgresReplicationLabels[replicationMode]}
              </dd>
            </div>
            <div>
              <dt>Storage GiB: server / draft</dt>
              <dd>
                {cluster.spec.storage} / {storage}
              </dd>
            </div>
            <div>
              <dt>Compute profile: server / draft</dt>
              <dd>
                {cluster.placement.compute.displayName} /{' '}
                {compute.resource?.find((profile) => profile.id === computeProfileId)
                  ?.displayName ??
                  (computeProfileId || 'Keep current')}
              </dd>
            </div>
          </dl>
          <Button disabled={mutation.busy} onClick={() => setReapplying(true)}>
            Review and reapply draft
          </Button>
        </Notice>
      )}
      {awaitingRefresh && (
        <Notice>Configuration was accepted. The page is loading its new revision.</Notice>
      )}
      <form
        className="database-form"
        onSubmit={(event) => {
          event.preventDefault()
          if (mutation.busy || !dirty || conflict || awaitingRefresh) return
          const profile = compute.resource?.find((item) => item.id === computeProfileId)
          if (
            !Number.isInteger(instances) ||
            instances < 1 ||
            (replicationMode === 'SynchronousHa' && instances < 3) ||
            !Number.isInteger(storage) ||
            storage < cluster.spec.storage ||
            (computeProfileId && (!hasHealthyCurrentQueryData(compute) || !profile))
          ) {
            setValidation(
              'Choose valid capacity and an available compute profile. Storage cannot shrink.',
            )
            return
          }
          setValidation('')
          const submitted = configuration
          const { instances: count, replicationMode: mode, storage: size } = changes
          void mutation
            .run(
              (signal) =>
                updatePostgresCluster(
                  api.baseUrl,
                  { ...cluster, revision: submitted.baseline.revision },
                  {
                    ...(count !== undefined && { instances: count }),
                    ...(mode && { replicationMode: mode }),
                    ...(size !== undefined && { storage: { sizeGb: size } }),
                    ...(profile && { placement: { computeProfile: profile.technicalName } }),
                  },
                  origin.credential(),
                  api.tenantId,
                  signal,
                ),
              async () => {
                setConfiguration(acceptedPostgresChanges(submitted))
                await onSaved()
                if (!origin.isCurrent()) return
                notifications.publish(`Configuration accepted for ${cluster.name}.`)
              },
            )
            .catch((error: unknown) => {
              if (origin.isCurrent() && isOutdated(error)) void onRefresh()
            })
        }}
      >
        <RequiredFieldsNote />
        <fieldset disabled={mutation.busy || awaitingRefresh}>
          <div className="form-grid">
            <Field
              label="Replication mode"
              hint="Synchronous HA requires three or more instances on separate worker hosts. Active metadata dependencies prevent downgrading this setting."
            >
              <select
                className="field__control"
                value={replicationMode}
                onChange={(event) => change('replicationMode', event.target.value)}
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
                onChange={(event) => change('instances', Number(event.target.value))}
              />
              {instancesError && <span className="field-error">{instancesError}</span>}
            </Field>
            <Field label="Storage per instance (GiB)" required>
              <input
                className="field__control"
                type="number"
                min={cluster.spec.storage}
                step="1"
                value={storage}
                onChange={(event) => change('storage', Number(event.target.value))}
              />
              {storageError && <span className="field-error">{storageError}</span>}
              {refusedDisks && <span className="field-error">{refusedDisks}</span>}
            </Field>
            <Field
              label="Compute profile"
              hint="Keeping the current profile preserves its resolved resource snapshot."
            >
              <select
                className="field__control"
                value={computeProfileId}
                onChange={(event) => change('computeProfileId', event.target.value)}
              >
                <option value="">Keep current · {cluster.placement.compute.displayName}</option>
                {/* The server changes nothing for the current profile, so a save of it would never end. */}
                {compute.resource
                  ?.filter(({ id }) => id !== cluster.placement.compute.profile.computeProfileId)
                  .map((profile) => (
                    <option key={profile.id} value={profile.id}>
                      {profile.displayName}
                    </option>
                  ))}
              </select>
              {computeError && <span className="field-error">{computeError}</span>}
            </Field>
          </div>
        </fieldset>
        {compute.error && (
          <Notice tone="error">
            {compute.error}
            <Button onClick={() => void compute.refresh()}>Retry compute profiles</Button>
          </Notice>
        )}
        {validation && <Notice tone="error">{validation}</Notice>}
        {!conflict && mutation.error instanceof Error && (
          <Notice tone="error">{mutation.error.message}</Notice>
        )}
        <div className="row-actions">
          <Button
            variant="primary"
            type="submit"
            disabled={mutation.busy || !dirty || conflict || awaitingRefresh}
          >
            {mutation.busy ? 'Saving…' : 'Save changes'}
          </Button>
          <Button disabled={mutation.busy || awaitingRefresh} onClick={() => setDiscarding(true)}>
            Discard changes
          </Button>
        </div>
      </form>
      {reapplying && (
        <ConfirmationDialog
          title="Reapply your changes?"
          confirmLabel="Reapply changes"
          onCancel={() => setReapplying(false)}
          onConfirm={() => {
            setConfiguration(reapplyPostgresChanges(configuration, cluster))
            mutation.clearError()
            setValidation('')
            setReapplying(false)
          }}
        >
          Only your changed fields ({Object.keys(changes).join(', ')}) will be applied to current
          revision {cluster.revision}. Unchanged fields keep the current server values. Review the
          result, then save.
        </ConfirmationDialog>
      )}
      {discarding && (
        <ConfirmationDialog
          title="Discard database changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setConfiguration(postgresConfiguration(cluster))
            mutation.clearError()
            setValidation('')
            setDiscarding(false)
          }}
        >
          The current server configuration will replace your unsaved draft.
        </ConfirmationDialog>
      )}
    </section>
  )
}

/** The server compares the version that the form started from. */
const isOutdated = (error: unknown) => error instanceof ApiError && error.status === 412
