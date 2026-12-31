// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { eraseSeaweedFS, fetchResourceGroup, getSeaweedFS, restoreSeaweedFS } from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import type { LostConnections } from '../../data/resourceDeletion'
import { useNow } from '../../hooks/useNow'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests, resourceInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import type { ResourcePlacement } from '../../types'
import { Button, EmptyState, Notice } from '../../ui/components'
import { EraseQuestion } from '../../ui/deletion/KeptResource'
import { LostConnectionsNotice } from '../../ui/DeletionConnections'
import { useLostConnections } from '../../ui/useLostConnections'
import { DeploymentDetails } from '../../ui/DeploymentDetails'
import { Disclosure } from '../../ui/Disclosure'
import { Facts, type Fact } from '../../ui/Facts'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PlacementFailure, ResourceStatus } from '../../ui/PlacementSummary'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { RunningNow } from '../../ui/RunningNow'
import { RecentChanges } from '../audit/RecentChanges'
import { ResourceActivity } from '../audit/ResourceActivity'
import { isUnsettled } from '../operations/deploymentStatus'
import { computeText } from '../operations/instanceFacts'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { telemetrySection } from '../telemetry/pages'
import { ServiceTelemetry } from '../telemetry/ServiceTelemetry'
import { ServiceTelemetryForm } from '../telemetry/ServiceTelemetryForm'
import { useDeploymentRetry } from '../operations/useDeploymentRetry'
import { useObservedPods, type ObservedPods } from '../operations/useObservedPods'
import { isClosing } from './closing'
import { BucketList } from './BucketList'
import { BucketPage } from './BucketPage'
import { lifecycleLabel } from '../../ui/deletion/retention'
import { MetadataCluster } from './MetadataCluster'
import { NewBucketForm } from './NewBucketForm'
import { isOutdated } from './outdated'
import { diskText, modeLabels, newBucket, seaweedFSList, seaweedFSSections } from './pages'
import { seaweedFSPermissions } from './permissions'
import { SeaweedFSConfiguration } from './SeaweedFSConfiguration'
import { SeaweedFSConnect } from './SeaweedFSConnect'
import { SeaweedFSCredentials } from './SeaweedFSCredentials'
import { SeaweedFSDeletionDialog } from './SeaweedFSDeletionDialog'
import { seaweedFSType, type SeaweedFSInstance } from './types'
import { WaitingForDeletion } from '../../ui/deletion/WaitingForDeletion'

type EndRetention = (
  ...sent: Parameters<typeof restoreSeaweedFS>
) => Promise<LostConnections | null>
const restore: EndRetention = async (...sent) => (await restoreSeaweedFS(...sent)).lostConnections
const erase: EndRetention = async (...sent) => {
  await eraseSeaweedFS(...sent)
  return null
}

export function SeaweedFSPage({
  id,
  section,
  item,
}: {
  id: string
  section: string
  /** The bucket of the section "Buckets", or the form that creates one. */
  item?: string
}) {
  const { api, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const realtime = resourceInterests('seaweedfs', api.tenantId, id)
  const details = useScopedQuery<SeaweedFSInstance>({
    scope: [api.baseUrl, api.tenantId],
    key: ['seaweedfs', 'detail', id],
    realtime,
    interval: 60000,
    resourceGroupId: (value) => value.resourceGroupId,
    load: (signal) => getSeaweedFS({ ...api, token: origin.credential() }, id, signal),
  })
  const instance = details.resource
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  const missing = details.errorStatus === 404 || (!instance && details.errorStatus === 400)
  // A deleted instance waits for days, so its deletion alone is no reason to read often.
  const reconciling = Boolean(
    instance && !missing && instance.placement && isUnsettled(instance.placement),
  )
  useVisibleRefresh(reconciling, details.refresh, 2500, realtime)
  const parent = { label: seaweedFSList, href: navigation.href('seaweedfs') }
  if (missing)
    return (
      <ResourceNotFound
        kind="SeaweedFS instance"
        parent={parent}
        deleted={instance?.lifecycle === 'Deleting' || instance?.lifecycle === 'Purging'}
      />
    )
  if (!instance)
    return (
      <div className="page">
        <PageHeader parent={parent} title="SeaweedFS instance" />
        <EmptyState
          title={
            details.status === 'error'
              ? 'Unable to open this SeaweedFS instance.'
              : 'Loading SeaweedFS instance…'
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
    instance,
    section,
    item,
    parent,
    error: details.error,
    onRefresh: details.refresh,
    onRefreshAfterWrite: details.refreshAfterWrite,
  }
  return instance.placement ? (
    <DeployedInstance {...shared} placement={instance.placement} />
  ) : (
    <Instance {...shared} />
  )
}

interface InstanceProps {
  instance: SeaweedFSInstance
  section: string
  item?: string
  parent: { label: string; href: string }
  /** Why the last read of the instance failed. */
  error: string
  onRefresh: () => Promise<SeaweedFSInstance | null>
  onRefreshAfterWrite: () => Promise<unknown>
}

function DeployedInstance({
  placement,
  ...instance
}: InstanceProps & { placement: ResourcePlacement }) {
  const pods = useObservedPods({ placement, resourceType: seaweedFSType })
  return <Instance {...instance} deployed={{ placement, pods }} />
}

function Instance({
  instance,
  section,
  item,
  parent,
  error,
  deployed,
  onRefresh,
  onRefreshAfterWrite,
}: InstanceProps & {
  /** Missing only while the server knows no deployment of the instance. */
  deployed?: { placement: ResourcePlacement; pods: ObservedPods }
}) {
  const { api, tenant, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const { id, resourceGroupId, spec, lifecycle, gitOps } = instance
  const inGroup = { resourceGroupId }
  const can = {
    write: tenant.can(seaweedFSPermissions.write, inGroup),
    delete: tenant.can(seaweedFSPermissions.delete, inGroup),
    credentialsRead: tenant.can(seaweedFSPermissions.credentialsRead, inGroup),
    credentialsRotate: tenant.can(seaweedFSPermissions.credentialsRotate, inGroup),
  }
  const canRetry = tenant.can(resourceDeploymentPermissions.write, inGroup)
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
  const [erasing, setErasing] = useState<SeaweedFSInstance | null>(null)
  const { lost, remember, forget } = useLostConnections(instance)
  const [configured, setConfigured] = useState(section === 'configuration')
  const [bucketDirty, setBucketDirty] = useState(false)
  const addingBucket = section === 'buckets' && item === newBucket
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [telemetryDirty, setTelemetryDirty] = useState(false)
  if (section === 'configuration' && !configured) setConfigured(true)
  const [detailsOpen, setDetailsOpen] = useState(false)
  const afterWrite = async () => {
    await Promise.all([
      onRefreshAfterWrite(),
      origin.invalidate([
        ['seaweedfs', 'inventory'],
        ['resource-groups'],
        ['overview'],
        ['search'],
        ['secrets'],
        ['operations'],
        ['health'],
        ['endpoints'],
        ['audit-records'],
      ]),
    ])
  }
  const active = lifecycle === 'Active'
  // An instance that Git prepared and never configured can be deleted too.
  const canDelete =
    canEditDesiredConfiguration(can.delete, gitOps) && (active || lifecycle === 'Prepared')
  // Somebody else can delete the instance while the dialog is open. Forget the dialog then, so that it does not come
  // back when the instance is restored.
  if (deleting && !canDelete) setDeleting(false)
  const canRestore = canEditDesiredConfiguration(can.write, gitOps) && lifecycle === 'Deleting'
  // An instance that Git removed can be erased too: the removal waits for exactly that.
  const canErase = can.delete && lifecycle === 'Deleting'
  if (erasing && !canErase) setErasing(null)
  const endRetention = (command: typeof restore, version: SeaweedFSInstance) => {
    mutation.clearError()
    void mutation
      .run(
        (signal) => command({ ...api, token: origin.credential() }, version, signal),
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
  // Its S3 gateway is closed, so the numbers of its pods would say that it starts.
  const retained = lifecycle === 'Deleting' || lifecycle === 'Purging'
  const now = useNow(retained, instance.revision)
  const facts: Fact[] = [
    ['Mode', modeLabels[spec.mode]],
    ['Disk for files', diskText(spec)],
    [
      'Metadata',
      spec.mode === 'SingleNode' ? (
        'On a disk of its own'
      ) : spec.existingPostgresId ? (
        <MetadataCluster id={spec.existingPostgresId} />
      ) : (
        'In a PostgreSQL cluster of its own'
      ),
    ],
  ]
  const compute: Fact[] = deployed
    ? [['Compute', `${computeText(deployed.placement.compute)} for each pod`]]
    : []
  const canConfigure = canEditDesiredConfiguration(can.write, gitOps) && active && Boolean(deployed)
  const failure = mutation.error instanceof Error ? mutation.error.message : null
  const state = lifecycleLabel(instance, now)
  const stopping = state === 'Deleted' && Boolean(deployed && isClosing(deployed.placement))
  // The server observes the generation of the deletion when the cluster has confirmed it.
  const unconfirmed =
    deployed && deployed.placement.observedGeneration < deployed.placement.desiredGeneration
  const telemetry = {
    resourceType: seaweedFSType,
    resourceId: id,
    resourceGroupId,
    name: instance.name,
    deleting: retained,
  }
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={instance.name}
      description={
        <>
          SeaweedFS in{' '}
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
          stopping={isClosing}
          lifecycle={state}
          placement={instance.placement}
          observed={retained ? null : deployed?.pods.current}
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
                    label: 'Delete SeaweedFS',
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
          <GitOwnershipNotice status={gitOps} />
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
            what="instance"
            item={instance}
            busy={mutation.busy}
            comesBack="the same files, buckets, keys and address, and opens its connections again"
            unfinished={
              unconfirmed
                ? 'Its S3 address is still closing. While its cluster is disabled or cannot be reached, it can stay open.'
                : undefined
            }
            onRestore={canRestore ? () => endRetention(restore, instance) : undefined}
            onErase={
              canErase
                ? () => {
                    mutation.clearError()
                    setErasing(instance)
                  }
                : undefined
            }
          />
          {deployed && !stopping && (
            <PlacementFailure
              placement={deployed.placement}
              newAttempt={
                active
                  ? 'A change of the tags starts a new attempt.'
                  : 'Ask a platform administrator to check the cluster.'
              }
              busy={mutation.busy}
              onRetry={
                canRetry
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
                ? 'The instance changed after this page loaded it, so nothing was done. Check it and try again.'
                : failure}
            </Notice>
          )}
        </>
      }
      section={section === telemetrySection ? 'overview' : section}
      sections={seaweedFSSections
        .filter((entry) => entry.id !== 'credentials' || can.credentialsRead)
        .map((entry) => ({
          ...entry,
          dirty:
            (entry.id === 'overview' && telemetryDirty) ||
            (entry.id === 'configuration' && configurationDirty) ||
            (entry.id === 'buckets' && bucketDirty),
        }))}
    >
      {section === 'overview' && (
        <>
          {active &&
            (deployed ? (
              <SeaweedFSConnect instance={instance} placement={deployed.placement} />
            ) : (
              <Notice>vPole knows no deployment of this instance, so it has no address.</Notice>
            ))}
          <div className="page-columns">
            {deployed && !retained && (
              <RunningNow counted pods={deployed.pods} facts={[...facts, ...compute]} />
            )}
            {retained && (
              <section className="panel" aria-label="What is kept">
                <h2 className="panel__title">What is kept</h2>
                <Facts facts={facts} />
                <p className="field__hint">
                  The disks count for the storage quota of the tenant until they are removed.
                </p>
              </section>
            )}
            <RecentChanges
              resourceType={seaweedFSType}
              resourceId={id}
              resourceGroupId={resourceGroupId}
              allHref={navigation.href('seaweedfs', id, 'activity')}
            />
          </div>
          <ServiceTelemetry service={telemetry} />
          {deployed && (
            <Disclosure title="Deployment details" open={detailsOpen} onToggle={setDetailsOpen}>
              <DeploymentDetails
                resourceType={seaweedFSType}
                resource={{
                  ...instance,
                  placement: deployed.placement,
                  storageProfileId: spec.storage.storageProfileId,
                }}
                what="the storage"
                operator="SeaweedFS operator"
                pods={deployed.pods}
                groupTags={group.resource?.tags}
              />
            </Disclosure>
          )}
        </>
      )}
      {/* A typed name survives a look at another section. */}
      {(addingBucket || bucketDirty) && (
        <div hidden={!addingBucket}>
          <NewBucketForm
            instance={instance}
            mayWrite={can.write}
            active={addingBucket}
            onDirtyChange={setBucketDirty}
            onChanged={afterWrite}
          />
        </div>
      )}
      {section === 'buckets' &&
        !addingBucket &&
        (item ? (
          <BucketPage
            key={item}
            instance={instance}
            bucketId={item}
            can={can}
            onChanged={afterWrite}
          />
        ) : (
          <BucketList instance={instance} />
        ))}
      {section === 'credentials' &&
        (can.credentialsRead ? (
          <SeaweedFSCredentials instance={instance} />
        ) : (
          <EmptyState title="Your tenant access does not include the credentials of this storage." />
        ))}
      {/* Stays mounted, so a draft survives a look at another section. */}
      {configured && (
        <div hidden={section !== 'configuration'}>
          <SeaweedFSConfiguration
            instance={instance}
            fixed={[...facts, ...compute]}
            mayWrite={can.write}
            canConfigure={canConfigure}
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
      {section === 'activity' && (
        <ResourceActivity
          resourceType={seaweedFSType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {deleting && canDelete && (
        <SeaweedFSDeletionDialog
          instance={instance}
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
          erasedWithIt="All its buckets are erased with it, also those that were deleted earlier. Its connections are deleted."
          busy={mutation.busy}
          failure={failure}
          onCancel={() => {
            mutation.clearError()
            setErasing(null)
          }}
          onConfirm={() => endRetention(erase, erasing)}
        />
      )}
    </ResourcePage>
  )
}
