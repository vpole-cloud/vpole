// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import {
  deleteWebService,
  fetchResourceGroup,
  fetchWebService,
  retryResourceDeployment,
} from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, ConfirmationDialog, EmptyState, Notice } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PlacementFailure } from '../../ui/PlacementSummary'
import { ResourceEndpoints } from '../../ui/ResourceEndpoints'
import { ResourceOperations } from '../../ui/ResourceOperations'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { RunningInstances } from '../../ui/RunningInstances'
import { RecentChanges } from '../audit/RecentChanges'
import { ResourceActivity } from '../audit/ResourceActivity'
import { isUnsettled } from '../operations/deploymentStatus'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { secretPermissions } from '../secrets/permissions'
import { startSourceBuild } from './buildApi'
import { ChangeList } from './ChangeList'
import { ChangePage } from './ChangePage'
import { imageDescription } from './imageModel'
import { invalidateWebServiceState } from './invalidate'
import { DeployAgainQuestion } from './ReleaseActions'
import { ServiceStatus } from './ServiceStatus'
import { webServiceSections, webServicesTitle, webServiceType } from './pages'
import {
  resourceConnectionPermissions,
  sourceBuildPermissions,
  webServicePermissions,
} from './permissions'
import type { WebService } from './types'
import { WebServiceDependencies } from './WebServiceDependencies'
import { WebServiceSettings } from './WebServiceSettings'
import { useMayDeploy } from './useMayDeploy'
import { useSourceBuildJobs } from './useSourceBuilds'
import { WithPods } from './WithPods'

interface Place {
  section: string
  /** The change that is open. */
  item?: string
}

export function WebServicePage({ id, ...place }: { id: string } & Place) {
  const { api, navigation } = useAppServices()
  const { credential, identity } = useApiScope(api)
  const realtime = (['web-services', 'operations', 'source-builds'] as const).map((topic) => ({
    topic,
    tenantId: api.tenantId,
    resourceId: id,
  }))
  const read = useScopedQuery<WebService>({
    scope: [api.baseUrl, api.tenantId],
    key: ['web-services', 'detail', id],
    realtime,
    interval: 60000,
    resourceGroupId: (value) => value.resourceGroupId,
    load: (signal) => fetchWebService(api.baseUrl, id, credential(), api.tenantId, signal),
  })
  const service = read.resource
  const { placement } = service ?? {}
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  const missing = read.errorStatus === 404 || (!service && read.errorStatus === 400)
  useVisibleRefresh(
    Boolean(
      !missing &&
      placement &&
      (service?.lifecycle === 'Deleting' ||
        placement.status === 'Prepared' ||
        isUnsettled(placement)),
    ),
    read.refresh,
    2500,
    realtime,
  )
  const parent = { label: webServicesTitle, href: navigation.href('web-services') }
  if (missing)
    return (
      <ResourceNotFound
        kind="web service"
        parent={parent}
        deleted={service?.lifecycle === 'Deleting'}
      />
    )
  if (!service)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Web service" />
        <EmptyState
          title={read.failure ? 'Unable to open this service.' : 'Loading service…'}
          error={Boolean(read.failure)}
        >
          {read.failure && (
            <>
              <p>{read.failure}</p>
              <Button onClick={() => void read.refresh()}>Try again</Button>
            </>
          )}
        </EmptyState>
      </div>
    )
  return (
    <Service
      key={`${identity}:${id}`}
      {...place}
      service={service}
      parent={parent}
      failure={read.failure}
      onRefresh={read.refresh}
      onRefreshAfterWrite={read.refreshAfterWrite}
    />
  )
}

function Service({
  service,
  section,
  item,
  parent,
  failure,
  onRefresh,
  onRefreshAfterWrite,
}: Place & {
  service: WebService
  parent: { label: string; href: string }
  /** Why the last read failed. It stays until a read succeeds. */
  failure: string
  onRefresh: () => Promise<WebService | null>
  onRefreshAfterWrite: () => Promise<WebService | null>
}) {
  const { api, tenant, navigation, notifications } = useAppServices()
  const scope = useApiScope(api)
  const { credential } = scope
  const { id, placement, resourceGroupId, gitOps } = service
  const inGroup = { resourceGroupId }
  const can = {
    write: tenant.can(webServicePermissions.write, inGroup),
    delete: tenant.can(webServicePermissions.delete, inGroup),
    build: tenant.can(sourceBuildPermissions.write, inGroup),
    retry: tenant.can(resourceDeploymentPermissions.write, inGroup),
  }
  const deleting = service.lifecycle === 'Deleting'
  // Desired configuration is editable only without a Git owner and after the first image.
  const editable = !gitOps && !deleting && service.spec.image !== null
  const canConfigure = can.write && editable
  const canDelete = canEditDesiredConfiguration(can.delete, gitOps) && !deleting
  const configurationId = service.spec.imageAuthority?.configurationId
  const canBuild = can.build && !deleting && Boolean(configurationId)
  const builds = useSourceBuildJobs(api, id, {
    enabled: canBuild && tenant.can(sourceBuildPermissions.read, inGroup),
    active: true,
  })
  const group = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'detail', resourceGroupId],
    realtime: groupInterests(api.tenantId, resourceGroupId),
    resourceGroupId,
    load: (signal) =>
      fetchResourceGroup(api.baseUrl, resourceGroupId, credential(), api.tenantId, signal),
  })
  // A permission change fences pending writes.
  const mutation = useScopedMutation(`${scope.identity}:${id}:${JSON.stringify(can)}`)
  const [confirming, setConfirming] = useState<'deploy' | 'delete' | null>(null)
  const mayDeploy = useMayDeploy(service)
  const [visited, setVisited] = useState<readonly string[]>([section])
  if (!visited.includes(section)) setVisited([...visited, section])
  const [settingsDirty, setSettingsDirty] = useState(false)
  const [connectionsDirty, setConnectionsDirty] = useState(false)
  useUnsavedChanges(settingsDirty || connectionsDirty, service.name)
  const afterWrite = async () => {
    await onRefreshAfterWrite()
    await invalidateWebServiceState(scope)
  }
  const build = () =>
    configurationId &&
    void mutation
      .run(
        () => startSourceBuild(api.baseUrl, configurationId, credential(), api.tenantId),
        async (job) => {
          navigation.openResource({
            resourceTypeId: webServiceType,
            resourceId: id,
            section: 'deployments',
            item: job.id,
          })
          // Opening a page clears the last message.
          notifications.publish(`A build of ${service.name} was started.`)
          await afterWrite()
        },
      )
      .catch(() => {})
  const retry = () =>
    placement &&
    void mutation
      .run(
        (signal) =>
          retryResourceDeployment(
            api.baseUrl,
            placement.deploymentId,
            placement.deploymentRevision,
            placement.desiredOperation,
            credential(),
            api.tenantId,
            signal,
          ),
        afterWrite,
      )
      .catch(() => {})
  const hostname = placement?.ingress?.hostnames[0]
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={service.name}
      description={
        <>
          {service.exposure.mode === 'Public' && hostname ? (
            <a href={`https://${hostname}`} target="_blank" rel="noopener noreferrer">
              {hostname}
            </a>
          ) : (
            'Web service'
          )}{' '}
          in{' '}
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
        <WithPods placement={placement}>
          {(pods) => <ServiceStatus service={service} observed={pods?.current} />}
        </WithPods>
      }
      actions={
        <>
          {canBuild && (
            <>
              {builds.running && (
                <a
                  id="running-build"
                  href={navigation.href('web-services', id, 'deployments', builds.running.id)}
                >
                  A build is running.
                </a>
              )}
              {/* Another build would make the running one fail. */}
              <Button
                variant="primary"
                disabled={mutation.busy || builds.isInitialLoading || Boolean(builds.running)}
                aria-describedby={builds.running && 'running-build'}
                onClick={build}
              >
                Deploy latest commit
              </Button>
            </>
          )}
          {(mayDeploy || canDelete) && (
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
                    ...(mayDeploy
                      ? [
                          {
                            id: 'deploy-again',
                            label: 'Deploy again',
                            onSelect: () => setConfirming('deploy'),
                          },
                        ]
                      : []),
                    ...(canDelete
                      ? [
                          {
                            id: 'delete',
                            label: 'Delete service',
                            danger: true,
                            onSelect: () => {
                              mutation.clearError()
                              setConfirming('delete')
                            },
                          },
                        ]
                      : []),
                  ],
                },
              ]}
            />
          )}
        </>
      }
      notices={
        <>
          <GitOwnershipNotice status={gitOps} />
          {failure && (
            <Notice tone="error">
              {failure} The last known state is shown.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
          {service.lifecycle === 'AwaitingFirstArtifact' && (
            <Notice>The service starts after its first successful build.</Notice>
          )}
          {service.lifecycle === 'Prepared' && (
            <Notice>
              The service is prepared and does not run yet. Choose its source in Configuration.
            </Notice>
          )}
          {deleting && <Notice>This service is being deleted.</Notice>}
          {placement && (
            <PlacementFailure
              placement={placement}
              busy={mutation.busy}
              onRetry={can.retry ? retry : undefined}
              newAttempt={
                mayDeploy
                  ? 'Deploy the service again or change its configuration to start a new attempt.'
                  : undefined
              }
            />
          )}
          {confirming !== 'delete' && mutation.error instanceof Error && (
            <Notice tone="error">{mutation.error.message}</Notice>
          )}
        </>
      }
      section={section}
      sections={webServiceSections.map(({ id, label }) => ({
        id,
        label,
        dirty:
          (id === 'configuration' && settingsDirty) || (id === 'connections' && connectionsDirty),
      }))}
    >
      {section === 'overview' && (
        <>
          <div className="page-columns">
            <section className="panel" aria-label="Running now">
              <h2 className="panel__title">Running now</h2>
              <WithPods placement={placement}>
                {(pods) =>
                  pods ? <RunningInstances pods={pods} /> : <p>This service does not run yet.</p>
                }
              </WithPods>
              <dl className="web-service-facts">
                <div>
                  <dt>Image</dt>
                  <dd>
                    <code>{imageDescription(service.spec)}</code>
                  </dd>
                </div>
                <div>
                  <dt>Internet access</dt>
                  <dd>{service.spec.internetAccess ? 'Allowed' : 'Blocked'}</dd>
                </div>
                {placement && (
                  <div>
                    <dt>Compute</dt>
                    <dd>{placement.compute.displayName}</dd>
                  </div>
                )}
              </dl>
            </section>
            <RecentChanges
              resourceType={webServiceType}
              resourceId={id}
              resourceGroupId={resourceGroupId}
              allHref={navigation.href('web-services', id, 'activity')}
            />
          </div>
          <ResourceEndpoints resourceType={webServiceType} resourceId={id} />
        </>
      )}
      {section === 'deployments' && (
        <WithPods placement={placement}>
          {(pods) =>
            item ? (
              <ChangePage
                key={item}
                service={service}
                changeId={item}
                pods={pods}
                onRefresh={onRefresh}
                onChanged={afterWrite}
              />
            ) : (
              <ChangeList
                service={service}
                pods={pods}
                onRefresh={onRefresh}
                onChanged={afterWrite}
              />
            )
          }
        </WithPods>
      )}
      {section === 'logs' && (
        <ResourceOperations
          live
          filter={{ resourceType: webServiceType, resourceId: id }}
          onAccepted={afterWrite}
        />
      )}
      {/* These two stay mounted, so a draft survives a look at another section. */}
      {visited.includes('connections') && (
        <div hidden={section !== 'connections'}>
          <WebServiceDependencies
            active={section === 'connections'}
            service={service}
            can={{
              configure: canConfigure,
              connect: tenant.can(resourceConnectionPermissions.write, inGroup) && editable,
              disconnect: tenant.can(resourceConnectionPermissions.delete, inGroup) && editable,
              bindSecrets: tenant.can(secretPermissions.write, inGroup) && editable,
              bindManagedSecrets:
                tenant.can(secretPermissions.managedBindingsWrite, inGroup) && editable,
            }}
            onDirtyChange={setConnectionsDirty}
            onChanged={afterWrite}
          />
        </div>
      )}
      {visited.includes('configuration') && (
        <div hidden={section !== 'configuration'}>
          <WebServiceSettings
            service={service}
            active={section === 'configuration'}
            canConfigure={canConfigure}
            canBuild={can.build && !deleting}
            onDirtyChange={setSettingsDirty}
            onRefresh={onRefresh}
            onChanged={afterWrite}
          />
        </div>
      )}
      {section === 'activity' && (
        <ResourceActivity
          resourceType={webServiceType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {confirming === 'deploy' && mayDeploy && (
        <DeployAgainQuestion
          service={service}
          onClose={() => setConfirming(null)}
          onAccepted={afterWrite}
        />
      )}
      {confirming === 'delete' && canDelete && (
        <ConfirmationDialog
          title={`Delete ${service.name}?`}
          confirmLabel="Delete service"
          busy={mutation.busy}
          onCancel={() => {
            mutation.clearError()
            setConfirming(null)
          }}
          onConfirm={() =>
            void mutation
              .run(
                () => deleteWebService(api.baseUrl, id, credential(), api.tenantId),
                async () => {
                  setConfirming(null)
                  await afterWrite()
                },
              )
              .catch(() => {})
          }
        >
          <p>
            This removes the service, its addresses and its instances. Databases and other resources
            that it uses stay.
          </p>
          {/* The page behind an open dialog cannot be read. */}
          {mutation.error instanceof Error && (
            <Notice tone="error">{mutation.error.message}</Notice>
          )}
        </ConfirmationDialog>
      )}
    </ResourcePage>
  )
}
