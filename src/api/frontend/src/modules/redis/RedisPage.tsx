// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import {
  ApiError,
  eraseRedisService,
  fetchRedisService,
  fetchResourceGroup,
  restoreRedisService,
} from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import type { LostConnections } from '../../data/resourceDeletion'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests, resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { RedisService, ResourcePlacement } from '../../types'
import { Button, EmptyState, Notice } from '../../ui/components'
import { LostConnectionsNotice } from '../../ui/DeletionConnections'
import { EraseQuestion } from '../../ui/deletion/KeptResource'
import { isDeleted, lifecycleLabel } from '../../ui/deletion/retention'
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
import { useLostConnections } from '../../ui/useLostConnections'
import { RecentChanges } from '../audit/RecentChanges'
import { ResourceActivity } from '../audit/ResourceActivity'
import { isUnsettled } from '../operations/deploymentStatus'
import { computeText, restarts } from '../operations/instanceFacts'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { telemetrySection } from '../telemetry/pages'
import { ServiceTelemetry } from '../telemetry/ServiceTelemetry'
import { ServiceTelemetryForm } from '../telemetry/ServiceTelemetryForm'
import { useDeploymentRetry } from '../operations/useDeploymentRetry'
import { useObservedPods, type ObservedPods } from '../operations/useObservedPods'
import { redisList, redisSections, redisType } from './pages'
import { redisPermissions } from './permissions'
import { RedisConfiguration } from './RedisConfiguration'
import { RedisConnect } from './RedisConnect'
import { RedisDeletionDialog } from './RedisDeletionDialog'

type EndRetention = (
  ...sent: Parameters<typeof restoreRedisService>
) => Promise<LostConnections | null>
const restore: EndRetention = async (...sent) =>
  (await restoreRedisService(...sent)).lostConnections
const erase: EndRetention = async (...sent) => {
  await eraseRedisService(...sent)
  return null
}

const isOutdated = (error: unknown) => error instanceof ApiError && error.status === 412

export function RedisPage({ id, section }: { id: string; section: string }) {
  const { api, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const realtime = resourceInterests('redis', api.tenantId, id)
  const details = useScopedQuery<RedisService>({
    scope: [api.baseUrl, api.tenantId],
    key: ['redis', 'detail', id],
    realtime,
    interval: 60000,
    resourceGroupId: (value) => value.resourceGroupId,
    load: (signal) => fetchRedisService(api.baseUrl, id, origin.credential(), api.tenantId, signal),
  })
  const redis = details.resource
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  const missing = details.errorStatus === 404 || (!redis && details.errorStatus === 400)
  const reconciling = Boolean(
    redis &&
    !missing &&
    (redis.lifecycle === 'Purging' || (redis.placement && isUnsettled(redis.placement))),
  )
  useVisibleRefresh(reconciling, details.refresh, 2500, realtime)
  const parent = { label: redisList, href: navigation.href('redis') }
  if (missing)
    return (
      <ResourceNotFound
        kind="Redis service"
        parent={parent}
        deleted={redis ? isDeleted(redis) : false}
      />
    )
  if (!redis)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Redis service" />
        <EmptyState
          title={
            details.status === 'error'
              ? 'Unable to open this Redis service.'
              : 'Loading Redis service…'
          }
          error={details.status === 'error'}
        >
          {details.error && <p>{details.error}</p>}
          {details.status === 'error' && (
            <Button onClick={() => void details.refresh()}>Try again</Button>
          )}
        </EmptyState>
      </div>
    )
  const shared = {
    redis,
    section,
    parent,
    error: details.error,
    onRefresh: details.refresh,
    onRefreshAfterWrite: details.refreshAfterWrite,
  }
  return redis.placement ? (
    <DeployedService {...shared} placement={redis.placement} />
  ) : (
    <Service {...shared} />
  )
}

interface ServiceProps {
  redis: RedisService
  section: string
  parent: { label: string; href: string }
  /** Why the last read of the service failed. */
  error: string
  onRefresh: () => Promise<RedisService | null>
  onRefreshAfterWrite: () => Promise<unknown>
}

function DeployedService({
  placement,
  ...service
}: ServiceProps & { placement: ResourcePlacement }) {
  const pods = useObservedPods({ placement, resourceType: redisType })
  return <Service {...service} deployed={{ placement, pods }} />
}

function Service({
  redis,
  section,
  parent,
  error,
  deployed,
  onRefresh,
  onRefreshAfterWrite,
}: ServiceProps & {
  /** Missing only while the server knows no deployment of the service. */
  deployed?: { placement: ResourcePlacement; pods: ObservedPods }
}) {
  const { api, tenant, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const { id, resourceGroupId, spec, lifecycle } = redis
  const inGroup = { resourceGroupId }
  const can = {
    write: tenant.can(redisPermissions.write, inGroup),
    delete: tenant.can(redisPermissions.delete, inGroup),
    retry: tenant.can(resourceDeploymentPermissions.write, inGroup),
  }
  // A permission change fences pending writes.
  const scopeKey = `${origin.identity}:${id}:${JSON.stringify(can)}`
  const group = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'detail', resourceGroupId],
    realtime: groupInterests(api.tenantId, resourceGroupId),
    resourceGroupId,
    load: (signal) =>
      fetchResourceGroup(api.baseUrl, resourceGroupId, origin.credential(), api.tenantId, signal),
  })
  const mutation = useScopedMutation(scopeKey)
  const retry = useDeploymentRetry()
  const [deleting, setDeleting] = useState(false)
  /** The version that the question about an erasure is about. */
  const [erasing, setErasing] = useState<RedisService | null>(null)
  const { lost, remember, forget } = useLostConnections(redis)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const [visited, setVisited] = useState(section === 'configuration')
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [telemetryDirty, setTelemetryDirty] = useState(false)
  if (section === 'configuration' && !visited) setVisited(true)
  const afterWrite = async () => {
    await Promise.all([
      onRefreshAfterWrite(),
      origin.invalidate([
        ['redis', 'inventory'],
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
  const canWrite = canEditDesiredConfiguration(can.write, redis.gitOps) && lifecycle === 'Active'
  // A service that Git prepared and never configured can be deleted too.
  const deleted = isDeleted(redis)
  const canDelete = canEditDesiredConfiguration(can.delete, redis.gitOps) && !deleted
  // Somebody else can delete the service while the dialog is open. Forget the dialog then, so that it does not come
  // back when the service is restored.
  if (deleting && !canDelete) setDeleting(false)
  const canRestore =
    canEditDesiredConfiguration(can.write, redis.gitOps) && lifecycle === 'Deleting'
  // A service that Git removed can be erased too: the removal waits for exactly that.
  const canErase = can.delete && lifecycle === 'Deleting'
  if (erasing && !canErase) setErasing(null)
  const endRetention = (command: EndRetention, version: RedisService) => {
    mutation.clearError()
    void mutation
      .run(
        (signal) => command(api.baseUrl, version, origin.credential(), api.tenantId, signal),
        async (notRestored) => {
          setErasing(null)
          remember(notRestored, version.revision)
          await afterWrite()
        },
      )
      .catch(async (failure: unknown) => {
        // Somebody was faster: show their version, so the reader decides against it.
        if (!isOutdated(failure)) return
        setErasing(null)
        await onRefresh()
      })
  }
  const failure = mutation.error instanceof Error ? mutation.error.message : null
  const now = useNow(deleted, redis.revision)
  // The server observes the generation of the stop when the cluster has confirmed it.
  const stopping =
    deployed && deployed.placement.observedGeneration < deployed.placement.desiredGeneration
  const telemetry = {
    resourceType: redisType,
    resourceId: id,
    resourceGroupId,
    name: redis.name,
    deleting: deleted,
  }
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={redis.name}
      description={
        <>
          Redis in{' '}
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
          lifecycle={lifecycleLabel(redis, now)}
          placement={redis.placement}
          observed={deleted ? undefined : deployed?.pods.current}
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
                    label: 'Delete Redis',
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
          <GitOwnershipNotice status={redis.gitOps} />
          {error && (
            <Notice tone="error">
              {error} Last fetched metadata is shown.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
          {lifecycle === 'Prepared' && (
            <Notice>Configuration is pending. No workload is running yet.</Notice>
          )}
          {lost && <LostConnectionsNotice lost={lost} onHide={forget} />}
          <WaitingForDeletion
            what="service"
            item={redis}
            busy={mutation.busy}
            comesBack="the same data and address, and opens its connections again"
            unfinished={
              stopping
                ? 'Redis is still stopping. While its cluster is disabled or cannot be reached, it can go on running.'
                : undefined
            }
            onRestore={canRestore ? () => endRetention(restore, redis) : undefined}
            onErase={
              canErase
                ? () => {
                    mutation.clearError()
                    setErasing(redis)
                  }
                : undefined
            }
          />
          {deployed && (
            <PlacementFailure
              placement={deployed.placement}
              newAttempt={
                deleted ? 'Ask a platform administrator to check the cluster.' : undefined
              }
              busy={mutation.busy}
              onRetry={
                can.retry
                  ? () =>
                      void mutation
                        .run(
                          (signal) =>
                            retry(deployed.placement.deploymentId, deployed.placement, signal),
                          afterWrite,
                        )
                        .catch(() => {})
                  : undefined
              }
            />
          )}
          {failure && !erasing && (
            <Notice tone="error">
              {isOutdated(mutation.error)
                ? 'The service changed after this page loaded it, so nothing was done. Check it and try again.'
                : failure}
            </Notice>
          )}
        </>
      }
      section={section === telemetrySection ? 'overview' : section}
      sections={redisSections.map((item) => ({
        ...item,
        dirty:
          (item.id === 'overview' && telemetryDirty) ||
          (item.id === 'configuration' && configurationDirty),
      }))}
    >
      {section === 'overview' && (
        <>
          {!deleted &&
            (deployed ? (
              <RedisConnect placement={deployed.placement} />
            ) : (
              <Notice>vPole knows no deployment of this service, so it has no address.</Notice>
            ))}
          <div className="page-columns">
            {deleted && (
              <section className="panel" aria-label="What is kept">
                <h2 className="panel__title">What is kept</h2>
                <Facts facts={[['Storage', `${spec.storage.sizeGb} GiB`]]} />
              </section>
            )}
            {deployed && !deleted && (
              <RunningNow
                pods={deployed.pods}
                facts={[
                  ['Restarts', restarts(deployed.pods)],
                  ['Storage', `${spec.storage.sizeGb} GiB`],
                  ['Compute', computeText(deployed.placement.compute)],
                ]}
              />
            )}
            <RecentChanges
              resourceType={redisType}
              resourceId={id}
              resourceGroupId={resourceGroupId}
              allHref={navigation.href('redis', id, 'activity')}
            />
          </div>
          <ServiceTelemetry service={telemetry} />
          {deployed && (
            <Disclosure title="Deployment details" open={detailsOpen} onToggle={setDetailsOpen}>
              <DeploymentDetails
                resourceType={redisType}
                resource={{
                  ...redis,
                  placement: deployed.placement,
                  storageProfileId: spec.storage.storageProfileId,
                }}
                what="Redis"
                pods={deployed.pods}
                groupTags={group.resource?.tags}
              />
            </Disclosure>
          )}
        </>
      )}
      {/* Stays mounted, so a draft survives a look at another section. */}
      {visited && (
        <div hidden={section !== 'configuration'}>
          <RedisConfiguration
            redis={redis}
            active={section === 'configuration'}
            mayWrite={can.write}
            canConfigure={canWrite && Boolean(deployed)}
            onDirtyChange={setConfigurationDirty}
            onRefresh={onRefresh}
            onSaved={afterWrite}
          />
        </div>
      )}
      <ServiceTelemetryForm
        service={telemetry}
        shown={section === telemetrySection}
        onDirtyChange={setTelemetryDirty}
      />
      {section === 'operations' && (
        <ResourceOperations
          live
          filter={{ resourceType: redisType, resourceId: id }}
          onAccepted={afterWrite}
          onRetry={
            can.retry
              ? ({ deployment }, signal) => retry(deployment.id, deployment.placement, signal)
              : undefined
          }
        />
      )}
      {section === 'activity' && (
        <ResourceActivity
          resourceType={redisType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {deleting && canDelete && (
        <RedisDeletionDialog
          redis={redis}
          scopeKey={scopeKey}
          onClose={() => setDeleting(false)}
          onDeleted={afterWrite}
          onOutdated={onRefresh}
        />
      )}
      {erasing?.deletionDeadlineUtc && (
        <EraseQuestion
          name={erasing.name}
          keptUntilUtc={erasing.deletionDeadlineUtc}
          busy={mutation.busy}
          failure={failure}
          onCancel={() => {
            setErasing(null)
            mutation.clearError()
          }}
          onConfirm={() => endRetention(erase, erasing)}
        />
      )}
    </ResourcePage>
  )
}
