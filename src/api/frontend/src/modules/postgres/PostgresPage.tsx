// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import {
  deletePostgresCluster,
  fetchPostgresCluster,
  fetchResourceGroup,
  retryResourceDeployment,
} from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests, resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'
import { Button, ConfirmationDialog, EmptyState, Notice } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PlacementFailure, ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceOperations } from '../../ui/ResourceOperations'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { RunningInstances } from '../../ui/RunningInstances'
import { RecentChanges } from '../audit/RecentChanges'
import { ResourceActivity } from '../audit/ResourceActivity'
import { isUnsettled } from '../operations/deploymentStatus'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { useObservedPods } from '../operations/useObservedPods'
import { postgresReplicationLabels } from './configurationModel'
import { postgresList, postgresSections, postgresType } from './pages'
import { postgresPermissions } from './permissions'
import { PostgresConfiguration } from './PostgresConfiguration'
import { PostgresConnect } from './PostgresConnect'
import { PostgresCredentials } from './PostgresCredentials'
import { PostgresDeploymentDetails } from './PostgresDeploymentDetails'

export function PostgresPage({ id, section }: { id: string; section: string }) {
  const { api, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const realtime = resourceInterests('postgres', api.tenantId, id)
  const details = useScopedQuery<PostgresCluster>({
    scope: [api.baseUrl, api.tenantId],
    key: ['postgres', 'detail', id],
    realtime,
    interval: 60000,
    resourceGroupId: (value) => value.resourceGroupId,
    load: (signal) =>
      fetchPostgresCluster(api.baseUrl, id, origin.credential(), api.tenantId, signal),
  })
  const cluster = details.resource
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  const missing = details.errorStatus === 404 || (!cluster && details.errorStatus === 400)
  const reconciling = Boolean(
    cluster && !missing && (cluster.lifecycle === 'Deleting' || isUnsettled(cluster.placement)),
  )
  useVisibleRefresh(reconciling, details.refresh, 2500, realtime)
  const parent = { label: postgresList, href: navigation.href('postgres') }
  if (missing)
    return (
      <ResourceNotFound
        kind="database"
        parent={parent}
        deleted={cluster?.lifecycle === 'Deleting'}
      />
    )
  if (!cluster)
    return (
      <div className="page">
        <PageHeader parent={parent} title="PostgreSQL database" />
        <EmptyState
          title={details.status === 'error' ? 'Unable to open this database.' : 'Loading database…'}
          error={details.status === 'error'}
        >
          {details.error && <p>{details.error}</p>}
          {details.status === 'error' && (
            <Button onClick={() => void details.refresh()}>Try again</Button>
          )}
        </EmptyState>
      </div>
    )
  return (
    <Database
      cluster={cluster}
      section={section}
      parent={parent}
      error={details.error}
      onRefresh={details.refresh}
      onRefreshAfterWrite={details.refreshAfterWrite}
    />
  )
}

function Database({
  cluster,
  section,
  parent,
  error,
  onRefresh,
  onRefreshAfterWrite,
}: {
  cluster: PostgresCluster
  section: string
  parent: { label: string; href: string }
  /** Why the last read of the database failed. */
  error: string
  onRefresh: () => Promise<PostgresCluster | null>
  onRefreshAfterWrite: () => Promise<unknown>
}) {
  const { api, tenant, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const { id, placement, resourceGroupId, spec } = cluster
  const inGroup = { resourceGroupId }
  const can = {
    write: tenant.can(postgresPermissions.write, inGroup),
    delete: tenant.can(postgresPermissions.delete, inGroup),
    credentialsRead: tenant.can(postgresPermissions.credentialsRead, inGroup),
    credentialsRotate: tenant.can(postgresPermissions.credentialsRotate, inGroup),
    retry: tenant.can(resourceDeploymentPermissions.write, inGroup),
  }
  // A permission change fences pending writes and unmounts revealed credentials.
  const scopeKey = `${origin.identity}:${id}:${JSON.stringify(can)}`
  const group = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'detail', resourceGroupId],
    realtime: groupInterests(api.tenantId, resourceGroupId),
    resourceGroupId,
    load: (signal) =>
      fetchResourceGroup(api.baseUrl, resourceGroupId, origin.credential(), api.tenantId, signal),
  })
  const pods = useObservedPods({ placement, resourceType: postgresType })
  const mutation = useScopedMutation(scopeKey)
  const [deleting, setDeleting] = useState(false)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const [visited, setVisited] = useState(section === 'configuration')
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [credentialsDirty, setCredentialsDirty] = useState(false)
  if (section === 'configuration' && !visited) setVisited(true)
  const afterWrite = async () => {
    await Promise.all([
      onRefreshAfterWrite(),
      origin.invalidate([
        ['postgres', 'inventory'],
        ['resource-groups'],
        ['overview'],
        ['search'],
        ['operations'],
        ['health'],
        ['endpoints'],
        ['audit-records'],
      ]),
    ])
  }
  const retry = () =>
    void mutation
      .run(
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
        afterWrite,
      )
      .catch(() => {})
  const operable = cluster.lifecycle === 'Active'
  const canWrite = canEditDesiredConfiguration(can.write && operable, cluster.gitOps)
  const canDelete = canEditDesiredConfiguration(can.delete && operable, cluster.gitOps)
  const canReadCredentials = can.credentialsRead && operable
  const canRotateCredentials = can.credentialsRotate && operable
  const credentials = can.credentialsRead || can.credentialsRotate
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={cluster.name}
      description={
        <>
          PostgreSQL {spec.version} in{' '}
          <a
            href={navigation.resourceHref({
              resourceTypeId: 'pole/resource-group',
              resourceId: resourceGroupId,
            })}
          >
            {group.resource?.name ?? resourceGroupId}
          </a>
        </>
      }
      status={
        <ResourceStatus
          lifecycle={cluster.lifecycle}
          placement={placement}
          observed={pods.current}
        />
      }
      actions={
        canDelete && (
          <Menu
            label="More actions"
            className="ui-menu--actions"
            trigger={
              <>
                More actions <ChevronIcon />
              </>
            }
            groups={[
              {
                items: [
                  {
                    id: 'delete',
                    label: 'Delete database',
                    danger: true,
                    onSelect: () => {
                      mutation.clearError()
                      setDeleting(true)
                    },
                  },
                ],
              },
            ]}
          />
        )
      }
      notices={
        <>
          <GitOwnershipNotice status={cluster.gitOps} />
          {error && (
            <Notice tone="error">
              {error} Last fetched metadata is shown.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
          {cluster.lifecycle === 'Deleting' && (
            <Notice>This database is being deleted. Wait for cleanup to complete.</Notice>
          )}
          <PlacementFailure
            placement={placement}
            busy={mutation.busy}
            onRetry={can.retry ? retry : undefined}
          />
          {!deleting && mutation.error instanceof Error && (
            <Notice tone="error">{mutation.error.message}</Notice>
          )}
        </>
      }
      section={section}
      sections={postgresSections
        .filter((item) => item.id !== 'credentials' || credentials)
        .map((item) => ({
          ...item,
          dirty:
            (item.id === 'configuration' && configurationDirty) ||
            (item.id === 'credentials' && credentialsDirty),
        }))}
    >
      {section === 'overview' && (
        <>
          <PostgresConnect
            key={`${scopeKey}:connect`}
            cluster={cluster}
            canReveal={canReadCredentials}
          />
          <div className="page-columns">
            <section className="panel" aria-label="Running now">
              <h2 className="panel__title">Running now</h2>
              <RunningInstances pods={pods} />
              <dl className="web-service-facts">
                <div>
                  <dt>Instances</dt>
                  <dd>{spec.instances}</dd>
                </div>
                <div>
                  <dt>Replication</dt>
                  <dd>{postgresReplicationLabels[spec.replicationMode]}</dd>
                </div>
                <div>
                  <dt>Restarts</dt>
                  <dd>
                    {pods.current
                      ? pods.current.pods.reduce((total, pod) => total + pod.restartCount, 0)
                      : 'Unknown'}
                  </dd>
                </div>
                <div>
                  <dt>Storage</dt>
                  <dd>{spec.storage} GiB each</dd>
                </div>
                <div>
                  <dt>Compute</dt>
                  <dd>
                    {placement.compute.displayName}: {placement.compute.requests.cpuMillis} mCPU,{' '}
                    {placement.compute.requests.memoryMi} MiB each
                  </dd>
                </div>
              </dl>
            </section>
            <RecentChanges
              resourceType={postgresType}
              resourceId={id}
              resourceGroupId={resourceGroupId}
              allHref={navigation.href('postgres', id, 'activity')}
            />
          </div>
          <Disclosure title="Deployment details" open={detailsOpen} onToggle={setDetailsOpen}>
            <PostgresDeploymentDetails cluster={cluster} pods={pods} tags={group.resource?.tags} />
          </Disclosure>
        </>
      )}
      {/* Stays mounted, so a draft survives a look at another section. */}
      {visited && (
        <div hidden={section !== 'configuration'}>
          {canWrite ? (
            <PostgresConfiguration
              cluster={cluster}
              active={section === 'configuration'}
              onDirtyChange={setConfigurationDirty}
              onRefresh={onRefresh}
              onSaved={afterWrite}
            />
          ) : (
            <EmptyState title="Database configuration is read-only." />
          )}
        </div>
      )}
      {section === 'credentials' && (canReadCredentials || canRotateCredentials) && (
        <PostgresCredentials
          key={scopeKey}
          cluster={cluster}
          canReveal={canReadCredentials}
          canRotate={canRotateCredentials}
          onDirtyChange={setCredentialsDirty}
          onChanged={afterWrite}
        />
      )}
      {!credentials && section === 'credentials' && (
        <EmptyState title="Your tenant access does not include database credentials." />
      )}
      {credentials && !operable && section === 'credentials' && (
        <EmptyState title="Credentials are available only while the database is active." />
      )}
      {section === 'operations' && (
        <ResourceOperations
          live
          filter={{ resourceType: postgresType, resourceId: id }}
          onAccepted={afterWrite}
          onRetry={
            can.retry
              ? (operation, signal) =>
                  retryResourceDeployment(
                    api.baseUrl,
                    operation.deployment.id,
                    operation.deployment.placement.deploymentRevision!,
                    operation.deployment.placement.desiredOperation!,
                    origin.credential(),
                    api.tenantId,
                    signal,
                  )
              : undefined
          }
        />
      )}
      {section === 'activity' && (
        <ResourceActivity
          resourceType={postgresType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {deleting && canDelete && (
        <ConfirmationDialog
          title={`Delete ${cluster.name}?`}
          confirmLabel="Delete database"
          busy={mutation.busy}
          onCancel={() => {
            mutation.clearError()
            setDeleting(false)
          }}
          onConfirm={() => {
            if (!canDelete) return
            void mutation
              .run(
                (signal) =>
                  deletePostgresCluster(api.baseUrl, id, origin.credential(), api.tenantId, signal),
                async () => {
                  setDeleting(false)
                  await afterWrite()
                },
              )
              .catch(() => {})
          }}
        >
          This removes the database workload and its storage. Applications using it will lose
          access.
          {/* The page behind an open dialog cannot be read. */}
          {mutation.error instanceof Error && (
            <Notice tone="error">{mutation.error.message}</Notice>
          )}
        </ConfirmationDialog>
      )}
    </ResourcePage>
  )
}
