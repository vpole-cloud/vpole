// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import {
  ApiError,
  createSeaweedFSBucket,
  getSeaweedFS,
  listSeaweedFSBuckets,
  restoreSeaweedFS,
  revealSeaweedFSCredential,
  retryResourceDeployment,
  rotateSeaweedFSBucketKey,
  updateSeaweedFSBucketLifecycle,
  updateSeaweedFSTags,
} from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { resourceInterests } from '../../realtime/resourceInterests'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import type { ResourcePlacement } from '../../types'
import { Button, ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { PlacementSummary, ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceHealth } from '../../ui/ResourceHealth'
import { ResourceEndpoints } from '../../ui/ResourceEndpoints'
import type { WorkspaceActions } from '../../ui/ResourceWorkspace'
import { Tabs, TabPanel } from '../../ui/Tabs'
import { ResourceActivity } from '../audit/ResourceActivity'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { SeaweedFSDeletionDialog } from './SeaweedFSDeletionDialog'
import type { SeaweedFSSection } from './SeaweedFSView'
import { seaweedFSPermissions } from './permissions'
import { seaweedFSType, type SeaweedFSBucket } from './types'

/** The deletion of the instance has its own dialog, because the user also confirms its connections. */
type PendingAction =
  | { operation: 'restore'; name: string; bucketId: string | null; revision: number }
  | { operation: 'delete' | 'rotate'; name: string; bucketId: string; revision: number }

const isOutdatedBucket = (error: unknown) =>
  error instanceof ApiError && error.code === 'seaweedfs.revision-conflict'
const isOutdated = (error: unknown) =>
  (error instanceof ApiError && error.status === 412) || isOutdatedBucket(error)

function Credentials({ id, bucketId }: { id: string; bucketId: string | null }) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${origin.identity}:${id}:${bucketId}`)
  const [values, setValues] = useState<{ accessKey: string; secretKey: string } | null>(null)
  const cancel = mutation.cancel
  useEffect(() => {
    const clear = () => {
      cancel()
      setValues(null)
    }
    window.addEventListener('blur', clear)
    document.addEventListener('visibilitychange', clear)
    return () => {
      window.removeEventListener('blur', clear)
      document.removeEventListener('visibilitychange', clear)
    }
  }, [cancel])
  return (
    <div>
      {values ? (
        <>
          <dl>
            <dt>Access key</dt>
            <dd>
              <code>{values.accessKey}</code>
            </dd>
            <dt>Secret key</dt>
            <dd>
              <code>{values.secretKey}</code>
            </dd>
          </dl>
          <Button onClick={() => setValues(null)}>Hide credentials</Button>
        </>
      ) : (
        <Button
          disabled={mutation.busy}
          onClick={() => {
            void mutation
              .run(
                (signal) =>
                  revealSeaweedFSCredential(
                    { ...api, token: origin.credential() },
                    id,
                    bucketId,
                    signal,
                  ),
                setValues,
              )
              .catch(() => {})
          }}
        >
          {bucketId ? 'Show bucket credentials' : 'Show administrator credentials'}
        </Button>
      )}
      {Boolean(mutation.error) && <Notice tone="error">Unable to retrieve credentials.</Notice>}
    </div>
  )
}

type InstanceProps = {
  id: string
  active: boolean
  section: SeaweedFSSection
  onSection: (section: SeaweedFSSection) => void
  actions: WorkspaceActions<SeaweedFSSection>
}

export function SeaweedFSResourceView(props: InstanceProps) {
  const { api } = useAppServices()
  const origin = useProviderInvalidation(api)
  return <InstanceDetails key={JSON.stringify([origin.identity, props.id])} {...props} />
}

function InstanceDetails({ id, active, section, onSection, actions }: InstanceProps) {
  const { api, tenant, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const scope = [api.baseUrl, api.tenantId]
  const [name, setName] = useState('')
  const [tags, setTags] = useState<{ revision: number; value: string } | null>(null)
  const [pending, setPending] = useState<PendingAction | null>(null)
  const [deleting, setDeleting] = useState(false)
  // Restore availability depends on the stored deadline; refresh the clock outside render.
  const [now, setNow] = useState<number | null>(null)
  useEffect(() => {
    const update = () => setNow(Date.now())
    const first = window.setTimeout(update, 0)
    const timer = window.setInterval(update, 15000)
    return () => {
      window.clearTimeout(first)
      window.clearInterval(timer)
    }
  }, [])
  const context = () => ({ ...api, token: origin.credential() })
  const realtime = resourceInterests('seaweedfs', api.tenantId, id)
  const detail = useScopedQuery({
    scope,
    key: ['seaweedfs', 'detail', id],
    active,
    realtime,
    interval: 15000,
    load: (signal) => getSeaweedFS(context(), id, signal),
  })
  const buckets = useScopedQuery({
    scope,
    key: ['seaweedfs', 'buckets', id],
    active,
    realtime,
    interval: 15000,
    load: (signal) => listSeaweedFSBuckets(context(), id, signal),
  })
  const instance = detail.resource
  const inGroup = { resourceGroupId: instance?.resourceGroupId }
  const can = {
    write: tenant.can(seaweedFSPermissions.write, inGroup),
    delete: tenant.can(seaweedFSPermissions.delete, inGroup),
    credentialsRead: tenant.can(seaweedFSPermissions.credentialsRead, inGroup),
    credentialsRotate: tenant.can(seaweedFSPermissions.credentialsRotate, inGroup),
    retry: tenant.can(resourceDeploymentPermissions.write, inGroup),
  }
  // A permission change fences pending writes and drops revealed credentials.
  const scopeKey = `${origin.identity}:${id}:${JSON.stringify(can)}:${active}`
  const mutation = useScopedMutation(scopeKey)
  const loaded = actions.loaded
  useEffect(() => {
    if (instance) loaded(id, instance.name)
  }, [id, instance, loaded])
  if (!instance)
    return detail.error ? (
      <Notice tone="error">Unable to load SeaweedFS.</Notice>
    ) : (
      <p>Loading instance…</p>
    )
  const available = instance.lifecycle === 'Active'
  const current = detail.isCurrent && active
  const canWrite = can.write && current
  // Bucket and credential operations stay manual; desired instance configuration belongs to its Git source.
  const managedByGit = Boolean(instance.gitOps)
  // Somebody else can delete the instance while the dialog is open. Forget the dialog then, so that it does not come
  // back when the instance is restored.
  const deletable = available || instance.lifecycle === 'Prepared'
  if (deleting && !deletable) setDeleting(false)
  const allowed = (operation: PendingAction['operation'], isBucket: boolean) =>
    current &&
    (isBucket || !managedByGit) &&
    (operation === 'delete'
      ? can.delete
      : operation === 'restore'
        ? can.write
        : can.credentialsRotate)
  const question = pending && allowed(pending.operation, pending.bucketId !== null) ? pending : null
  const refresh = () =>
    origin.invalidate([['seaweedfs'], ['resource-groups'], ['search'], ['overview'], ['secrets']])
  const run = (action: (signal: AbortSignal) => Promise<unknown>, accepted: () => void) => {
    void mutation
      .run(action, () => {
        accepted()
        void refresh()
      })
      .catch(async (failure: unknown) => {
        // Somebody else changed the instance or the bucket: load their version, so the user decides against it.
        if (!isOutdated(failure)) return
        setPending(null)
        await Promise.all([detail.refresh(), buckets.refresh()])
      })
  }
  const confirm = (action: PendingAction, signal: AbortSignal) => {
    const { operation, name, bucketId, revision } = action
    if (operation === 'rotate')
      return rotateSeaweedFSBucketKey(context(), id, bucketId, revision, signal)
    if (bucketId !== null)
      return updateSeaweedFSBucketLifecycle(context(), id, bucketId, operation, revision, signal)
    return restoreSeaweedFS(context(), { id, name, revision }, signal)
  }
  const retry = (placement: ResourcePlacement) =>
    run(
      (signal) =>
        retryResourceDeployment(
          api.baseUrl,
          placement.deploymentId,
          placement.deploymentRevision,
          placement.desiredOperation,
          origin.credential(),
          api.tenantId,
          signal,
        ),
      () => {},
    )
  function lifecycleAction(
    item: {
      id: string
      name: string
      revision: number
      lifecycle: string
      deletionDeadlineUtc?: string | null
    },
    isBucket: boolean,
  ) {
    if (isBucket && (!available || !buckets.isCurrent)) return null
    // A prepared instance never ran and can only be deleted. Restore is offered only before the stored deadline;
    // a prepared instance's deletion is due at once.
    const restorable =
      item.lifecycle === 'Deleting' &&
      now !== null &&
      Boolean(item.deletionDeadlineUtc) &&
      Date.parse(item.deletionDeadlineUtc!) > now
    const operation =
      item.lifecycle === 'Active' || (!isBucket && item.lifecycle === 'Prepared')
        ? 'delete'
        : restorable
          ? 'restore'
          : null
    if (!operation || !allowed(operation, isBucket)) return null
    return (
      <Button
        disabled={mutation.busy}
        onClick={() => {
          const { name, revision } = item
          mutation.clearError()
          if (isBucket) setPending({ operation, name, revision, bucketId: item.id })
          else if (operation === 'restore')
            setPending({ operation, name, revision, bucketId: null })
          else setDeleting(true)
        }}
      >
        {operation === 'delete' ? 'Delete' : 'Restore'} {isBucket ? 'bucket' : 'instance'}
      </Button>
    )
  }
  // The overview stays mounted behind the Activity tab: stop its polling and drop revealed credentials there.
  const overview = active && section === 'overview'
  const credential = (bucket: SeaweedFSBucket | null) =>
    overview &&
    available &&
    current &&
    can.credentialsRead &&
    (bucket ? bucket.lifecycle === 'Active' && buckets.isCurrent : true) && (
      <Credentials
        key={JSON.stringify([
          origin.identity,
          can.credentialsRead,
          id,
          bucket?.id,
          bucket?.revision,
          instance.revision,
        ])}
        id={id}
        bucketId={bucket?.id ?? null}
      />
    )
  return (
    <section className="panel ui-stack">
      <header className="ui-page-header">
        <div className="page-header__title">
          <h1>{instance.name}</h1>
          <ResourceStatus lifecycle={instance.lifecycle} placement={instance.placement} />
        </div>
        <Button
          disabled={mutation.busy}
          onClick={() => {
            void detail.refresh()
            void buckets.refresh()
          }}
        >
          Refresh SeaweedFS
        </Button>
        {lifecycleAction(instance, false)}
      </header>
      <p>
        {instance.spec.mode === 'Replicated' ? 'Replicated on three nodes' : 'Single node'} ·{' '}
        {instance.spec.storage.sizeGb} GiB per volume server
      </p>
      {instance.spec.mode === 'Replicated' && (
        <p>
          Filer metadata uses{' '}
          {instance.spec.existingPostgresId ? (
            <Button
              onClick={() =>
                navigation.openResource({
                  resourceTypeId: 'pole/postgresql',
                  resourceId: instance.spec.existingPostgresId!,
                })
              }
            >
              existing PostgreSQL cluster
            </Button>
          ) : (
            'a dedicated CNPG cluster'
          )}
          .
        </p>
      )}
      <Tabs
        id={`seaweedfs-${id}`}
        label={`${instance.name} sections`}
        variant="section"
        activeId={section}
        onSelect={(value) => onSection(value as SeaweedFSSection)}
        tabs={[
          { id: 'overview', label: 'Overview' },
          { id: 'activity', label: 'Activity' },
        ]}
      />
      <TabPanel id={`seaweedfs-${id}`} tabId="overview" activeId={section}>
        <GitOwnershipNotice status={instance.gitOps} />
        {instance.lifecycle === 'Prepared' && (
          <Notice>Configuration is pending. No workload is running yet.</Notice>
        )}
        {available && canWrite && !managedByGit ? (
          <form
            onSubmit={(event) => {
              event.preventDefault()
              if (!tags) return
              run(
                (signal) =>
                  updateSeaweedFSTags(
                    context(),
                    { id, name: instance.name, revision: tags.revision },
                    [
                      ...new Set(
                        tags.value
                          .split(',')
                          .map((tag) => tag.trim())
                          .filter(Boolean),
                      ),
                    ],
                    signal,
                  ),
                () => setTags(null),
              )
            }}
          >
            <Field label="Tags">
              <input
                className="field__control"
                value={tags?.value ?? instance.tags.join(', ')}
                onChange={(event) =>
                  setTags({
                    revision: tags?.revision ?? instance.revision,
                    value: event.target.value,
                  })
                }
              />
            </Field>
            {tags && tags.revision !== instance.revision && (
              <Notice tone="error">
                The instance changed since revision {tags.revision}. Your tags are not saved yet.
                <p>
                  Server tags: {instance.tags.join(', ') || 'No tags'} · Your tags:{' '}
                  {tags.value || 'No tags'}.
                </p>
                <Button onClick={() => setTags({ ...tags, revision: instance.revision })}>
                  Keep my tags
                </Button>
              </Notice>
            )}
            <Button
              type="submit"
              disabled={mutation.busy || tags === null || tags.revision !== instance.revision}
            >
              Save tags
            </Button>
            {tags && <Button onClick={() => setTags(null)}>Discard tag changes</Button>}
          </form>
        ) : (
          instance.tags.length > 0 && <p>Tags · {instance.tags.join(', ')}</p>
        )}
        {instance.deletionDeadlineUtc && (
          <p>
            Scheduled for permanent deletion at{' '}
            {new Date(instance.deletionDeadlineUtc).toLocaleString()}.
          </p>
        )}
        {detail.error && <Notice tone="error">Could not refresh the instance.</Notice>}
        {instance.placement && (
          <>
            <PlacementSummary
              placement={instance.placement}
              busy={mutation.busy}
              onRetry={can.retry && current ? () => retry(instance.placement!) : undefined}
            />
            {available && (
              <ResourceHealth
                placements={[instance.placement]}
                active={overview}
                resourceType={seaweedFSType}
              />
            )}
          </>
        )}
        {available && (
          <>
            <ResourceEndpoints resourceType={seaweedFSType} resourceId={id} active={overview} />
            <p>
              With a Private Access grant, open a local tunnel using{' '}
              <code>pole forward seaweedfs/{instance.name}</code>.
            </p>
            {credential(null)}
          </>
        )}
        <h2>Buckets</h2>
        {available && canWrite && (
          <form
            onSubmit={(event) => {
              event.preventDefault()
              run(
                (signal) => createSeaweedFSBucket(context(), id, name.trim(), signal),
                () => setName(''),
              )
            }}
          >
            <RequiredFieldsNote />
            <Field label="Bucket name">
              <input
                className="field__control"
                value={name}
                onChange={(event) => setName(event.target.value)}
                required
                minLength={3}
                maxLength={63}
              />
            </Field>
            <Button type="submit" disabled={mutation.busy}>
              Create bucket
            </Button>
          </form>
        )}
        {buckets.error && <Notice tone="error">Could not load the bucket list.</Notice>}
        {buckets.status === 'success' && buckets.resource?.length === 0 && <p>No buckets yet.</p>}
        {buckets.resource?.map((bucket) => (
          <section key={bucket.id} className="panel">
            <h3>{bucket.name}</h3>
            <p>{bucket.lifecycle}</p>
            {bucket.deletionDeadlineUtc && (
              <p>
                Scheduled for permanent deletion at{' '}
                {new Date(bucket.deletionDeadlineUtc).toLocaleString()}.
              </p>
            )}
            {credential(bucket)}
            <div className="row-actions">
              {available && bucket.lifecycle === 'Active' && (
                <>
                  <Button
                    onClick={() =>
                      navigation.openResource({
                        resourceTypeId: 'pole/secret',
                        resourceId: bucket.secretId,
                      })
                    }
                  >
                    Open workload Secret
                  </Button>
                  {allowed('rotate', true) && (
                    <Button
                      disabled={mutation.busy || !buckets.isCurrent}
                      onClick={() => {
                        mutation.clearError()
                        setPending({
                          operation: 'rotate',
                          name: bucket.name,
                          bucketId: bucket.id,
                          revision: bucket.revision,
                        })
                      }}
                    >
                      Rotate key
                    </Button>
                  )}
                </>
              )}
              {lifecycleAction(bucket, true)}
            </div>
          </section>
        ))}
      </TabPanel>
      <TabPanel id={`seaweedfs-${id}`} tabId="activity" activeId={section}>
        {active && section === 'activity' && (
          <ResourceActivity
            resourceType={seaweedFSType}
            resourceId={id}
            resourceGroupId={inGroup.resourceGroupId}
          />
        )}
      </TabPanel>
      {Boolean(mutation.error) && !question && (
        <Notice tone="error">
          {isOutdated(mutation.error)
            ? `The ${isOutdatedBucket(mutation.error) ? 'bucket' : 'instance'} changed after this page loaded it, so nothing was done. Check it and try again.`
            : 'The request failed. Refresh the instance before retrying.'}
        </Notice>
      )}
      {question && (
        <ConfirmationDialog
          title={`${question.operation === 'rotate' ? 'Rotate key for' : question.operation === 'restore' ? 'Restore' : 'Delete'} ${question.name}?`}
          confirmLabel={
            question.operation === 'rotate'
              ? 'Rotate key'
              : question.operation === 'delete'
                ? 'Delete'
                : 'Restore'
          }
          busy={mutation.busy}
          failure={mutation.error instanceof Error ? mutation.error.message : null}
          onCancel={() => {
            mutation.clearError()
            setPending(null)
          }}
          onConfirm={() =>
            run(
              (signal) => confirm(question, signal),
              () => setPending(null),
            )
          }
        >
          {question.operation === 'delete'
            ? 'Access will close. Data is retained until the scheduled deletion time.'
            : question.operation === 'rotate'
              ? 'Clients using the old key will need the new credential.'
              : question.bucketId === null
                ? 'The instance will become available after reconciliation. Its connections do not come back: create them again.'
                : 'The resource will become available after reconciliation.'}
        </ConfirmationDialog>
      )}
      {deleting && deletable && allowed('delete', false) && (
        <SeaweedFSDeletionDialog
          instance={instance}
          scopeKey={scopeKey}
          onClose={() => setDeleting(false)}
          onDeleted={refresh}
          onOutdated={detail.refresh}
        />
      )}
    </section>
  )
}
