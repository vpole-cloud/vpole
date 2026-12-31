// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import {
  erasePostgresCluster,
  fetchPostgresCluster,
  fetchResourceGroup,
  restorePostgresCluster,
} from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests, resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { PostgresCluster } from '../../types'
import { Button, EmptyState, Notice } from '../../ui/components'
import { LostConnectionsNotice } from '../../ui/DeletionConnections'
import { EraseQuestion } from '../../ui/deletion/KeptResource'
import { isDeleted, lifecycleLabel } from '../../ui/deletion/retention'
import { useRetention } from '../../ui/deletion/useRetention'
import { WaitingForDeletion } from '../../ui/deletion/WaitingForDeletion'
import { DeploymentDetails } from '../../ui/DeploymentDetails'
import { Disclosure } from '../../ui/Disclosure'
import { Facts } from '../../ui/Facts'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PlacementFailure, ResourceStatus } from '../../ui/PlacementSummary'
import { ResourceOperations } from '../../ui/ResourceOperations'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { RunningNow } from '../../ui/RunningNow'
import { RecentChanges } from '../audit/RecentChanges'
import { ResourceActivity } from '../audit/ResourceActivity'
import { deploymentStatus, isUnsettled } from '../operations/deploymentStatus'
import { computeText, restarts } from '../operations/instanceFacts'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { telemetrySection } from '../telemetry/pages'
import { ServiceTelemetry } from '../telemetry/ServiceTelemetry'
import { ServiceTelemetryForm } from '../telemetry/ServiceTelemetryForm'
import { useDeploymentRetry } from '../operations/useDeploymentRetry'
import { useObservedPods } from '../operations/useObservedPods'
import { postgresReplicationLabels } from './configurationModel'
import { postgresList, postgresSections, postgresType } from './pages'
import { postgresPermissions } from './permissions'
import { PostgresConfiguration } from './PostgresConfiguration'
import { PostgresConnect } from './PostgresConnect'
import { PostgresCredentials } from './PostgresCredentials'
import { PostgresDeletionDialog } from './PostgresDeletionDialog'
import { stopOf, unfinishedStop } from './stop'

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
    cluster && !missing && (cluster.lifecycle === 'Purging' || isUnsettled(cluster.placement)),
  )
  useVisibleRefresh(reconciling, details.refresh, 2500, realtime)
  const parent = { label: postgresList, href: navigation.href('postgres') }
  if (missing)
    return (
      <ResourceNotFound
        kind="database"
        parent={parent}
        deleted={cluster ? isDeleted(cluster) : false}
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
  const retryDeployment = useDeploymentRetry()
  const [deleting, setDeleting] = useState(false)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const [visited, setVisited] = useState(section === 'configuration')
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [credentialsDirty, setCredentialsDirty] = useState(false)
  const [telemetryDirty, setTelemetryDirty] = useState(false)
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
      .run((signal) => retryDeployment(placement.deploymentId, placement, signal), afterWrite)
      .catch(() => {})
  const operable = cluster.lifecycle === 'Active'
  const deleted = isDeleted(cluster)
  const canWrite = canEditDesiredConfiguration(can.write && operable, cluster.gitOps)
  // A database that Git prepared and never configured can be deleted too.
  const canDelete = canEditDesiredConfiguration(can.delete, cluster.gitOps) && !deleted
  // Somebody else can delete the database while the dialog is open. Forget the dialog then, so that it does not come
  // back when the database is restored.
  if (deleting && !canDelete) setDeleting(false)
  const kept = cluster.lifecycle === 'Deleting'
  const retention = useRetention({
    what: 'database',
    item: cluster,
    mutation,
    canRestore: canEditDesiredConfiguration(can.write, cluster.gitOps) && kept,
    // A database that Git removed can be erased too: the removal waits for exactly that.
    canErase: can.delete && kept,
    restore: (version, signal) =>
      restorePostgresCluster(api.baseUrl, version, origin.credential(), api.tenantId, signal),
    erase: (version, signal) =>
      erasePostgresCluster(api.baseUrl, version, origin.credential(), api.tenantId, signal),
    onDone: afterWrite,
    onOutdated: onRefresh,
  })
  const now = useNow(deleted, cluster.revision)
  const stop = stopOf(placement, pods)
  const canReadCredentials = can.credentialsRead && operable
  const canRotateCredentials = can.credentialsRotate && operable
  const credentials = can.credentialsRead || can.credentialsRotate
  const telemetry = {
    resourceType: postgresType,
    resourceId: id,
    resourceGroupId,
    name: cluster.name,
    deleting: deleted,
  }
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
          stopsWhenDeleted
          stopping={() =>
            ['requested', 'running'].includes(stop) &&
            placement.desiredOperation === 'Apply' &&
            deploymentStatus(placement).kind === 'normal'
          }
          lifecycle={lifecycleLabel(cluster, now)}
          placement={placement}
          observed={deleted ? undefined : pods.current}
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
                    onSelect: () => setDeleting(true),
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
          {cluster.lifecycle === 'Prepared' && (
            <Notice>Configuration is pending. No workload is running yet.</Notice>
          )}
          {retention.lost && (
            <LostConnectionsNotice lost={retention.lost} onHide={retention.hideLost} />
          )}
          <WaitingForDeletion
            what="database"
            item={cluster}
            busy={mutation.busy}
            comesBack="the same data, password and address, and opens its connections again"
            unfinished={unfinishedStop[stop]}
            onRestore={retention.onRestore}
            onErase={retention.onErase}
          />
          <PlacementFailure
            placement={placement}
            newAttempt={deleted ? 'Ask a platform administrator to check the cluster.' : undefined}
            busy={mutation.busy}
            onRetry={can.retry ? retry : undefined}
          />
          {retention.failure && <Notice tone="error">{retention.failure}</Notice>}
        </>
      }
      section={section === telemetrySection ? 'overview' : section}
      sections={postgresSections
        .filter((item) => item.id !== 'credentials' || credentials)
        .map((item) => ({
          ...item,
          dirty:
            (item.id === 'overview' && telemetryDirty) ||
            (item.id === 'configuration' && configurationDirty) ||
            (item.id === 'credentials' && credentialsDirty),
        }))}
    >
      {section === 'overview' && (
        <>
          {!deleted && (
            <PostgresConnect
              key={`${scopeKey}:connect`}
              cluster={cluster}
              canReveal={canReadCredentials}
            />
          )}
          <div className="page-columns">
            {deleted ? (
              <section className="panel" aria-label="What is kept">
                <h2 className="panel__title">What is kept</h2>
                <Facts
                  facts={[
                    ['Instances', spec.instances],
                    ['Storage', `${spec.storage} GiB each`],
                  ]}
                />
              </section>
            ) : (
              <RunningNow
                pods={pods}
                facts={[
                  ['Instances', spec.instances],
                  ['Replication', postgresReplicationLabels[spec.replicationMode]],
                  ['Restarts', restarts(pods)],
                  ['Storage', `${spec.storage} GiB each`],
                  ['Compute', `${computeText(placement.compute)} each`],
                ]}
              />
            )}
            <RecentChanges
              resourceType={postgresType}
              resourceId={id}
              resourceGroupId={resourceGroupId}
              allHref={navigation.href('postgres', id, 'activity')}
            />
          </div>
          <ServiceTelemetry service={telemetry} />
          <Disclosure title="Deployment details" open={detailsOpen} onToggle={setDetailsOpen}>
            <DeploymentDetails
              resourceType={postgresType}
              resource={{ ...cluster, storageProfileId: spec.storageProfileId }}
              what="the database"
              operator="CloudNativePG"
              pods={pods}
              groupTags={group.resource?.tags}
            />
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
      <ServiceTelemetryForm
        service={telemetry}
        shown={section === telemetrySection}
        onDirtyChange={setTelemetryDirty}
      />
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
              ? ({ deployment }, signal) =>
                  retryDeployment(deployment.id, deployment.placement, signal)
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
        <PostgresDeletionDialog
          cluster={cluster}
          scopeKey={scopeKey}
          onClose={() => setDeleting(false)}
          onDeleted={afterWrite}
          onOutdated={onRefresh}
        />
      )}
      {retention.question && <EraseQuestion {...retention.question} />}
    </ResourcePage>
  )
}
