// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { fetchResourceDeploymentSet, fetchResourceGroup } from '../../api'
import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useApiScope } from '../../data/useApiScope'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, EmptyState, Notice } from '../../ui/components'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { PlacementFailure } from '../../ui/PlacementSummary'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { ResourceActivity } from '../audit/ResourceActivity'
import { isUnsettled } from '../operations/deploymentStatus'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { useDeploymentRetry } from '../operations/useDeploymentRetry'
import { fetchFunction, fetchFunctionReleases } from './api'
import { DeployAgainQuestion } from './DeployAgainQuestion'
import { newestRelease } from './functionConnections'
import { FunctionConfiguration } from './FunctionConfiguration'
import { FunctionConnections } from './FunctionConnections'
import { FunctionDeletionDialog } from './FunctionDeletionDialog'
import { FunctionDeployments } from './FunctionDeployments'
import { FunctionOverview } from './FunctionOverview'
import { FunctionRuns } from './FunctionRuns'
import { FunctionStatus } from './FunctionStatus'
import { handlersText, isChanging, servingRelease } from './model'
import { functionSections, functionsTitle, functionType } from './pages'
import { functionPermissions } from './permissions'
import { ReleaseProblem } from './ReleaseProblem'
import type { FunctionDetails } from './types'
import { useRefreshOn } from './useRefreshOn'

export function FunctionPage({
  id,
  section,
  item,
}: {
  id: string
  section: string
  item?: string
}) {
  const { api, navigation } = useAppServices()
  const { credential, identity } = useApiScope(api)
  const read = useScopedQuery<FunctionDetails>({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'detail', id],
    // The server sends no events about functions.
    interval: 20000,
    resourceGroupId: (value) => value.functionApp.resourceGroupId,
    load: (signal) => fetchFunction(api.baseUrl, id, credential(), api.tenantId, signal),
  })
  const details = read.resource
  // A malformed ID is refused before it is looked up; for the reader it is the same missing page.
  const missing = read.errorStatus === 404 || (!details && read.errorStatus === 400)
  useVisibleRefresh(
    Boolean(!missing && details && isChanging(details.functionApp)),
    read.refresh,
    2500,
  )
  const parent = { label: functionsTitle, href: navigation.href('functions') }
  if (missing)
    return (
      <ResourceNotFound
        kind="function"
        parent={parent}
        deleted={details?.functionApp.status === 'Deleting'}
      />
    )
  if (!details)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Function" />
        <EmptyState
          title={read.failure ? 'Unable to open this function.' : 'Loading function…'}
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
    <OpenFunction
      key={`${identity}:${id}`}
      details={details}
      section={section}
      item={item}
      parent={parent}
      failure={read.failure}
      onRefresh={read.refresh}
      onRefreshAfterWrite={read.refreshAfterWrite}
    />
  )
}

function OpenFunction({
  details,
  section,
  item,
  parent,
  failure,
  onRefresh,
  onRefreshAfterWrite,
}: {
  details: FunctionDetails
  section: string
  item?: string
  parent: { label: string; href: string }
  /** Why the last read failed. It stays until a read succeeds. */
  failure: string
  onRefresh: () => Promise<unknown>
  onRefreshAfterWrite: () => Promise<unknown>
}) {
  const { api, tenant, navigation } = useAppServices()
  const { credential, identity, invalidate } = useProviderInvalidation(api)
  const { functionApp } = details
  const { id, resourceGroupId, handlerCounts, status } = functionApp
  const changing = isChanging(functionApp)
  const releases = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'releases', id],
    interval: changing ? 5000 : 20000,
    resourceGroupId,
    load: (signal) => fetchFunctionReleases(api.baseUrl, id, credential(), api.tenantId, signal),
  })
  // A release appeared, became live or failed.
  useRefreshOn(
    [
      status,
      functionApp.revision,
      functionApp.activeRevisionId,
      functionApp.pendingRevisionId,
    ].join(),
    releases.refreshAfterWrite,
  )
  const group = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'detail', resourceGroupId],
    realtime: groupInterests(api.tenantId, resourceGroupId),
    resourceGroupId,
    load: (signal) =>
      fetchResourceGroup(api.baseUrl, resourceGroupId, credential(), api.tenantId, signal),
  })
  const [confirming, setConfirming] = useState<'deploy' | 'delete' | null>(null)
  const [visited, setVisited] = useState(section === 'configuration')
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [connectionsVisited, setConnectionsVisited] = useState(section === 'connections')
  const [connectionsDirty, setConnectionsDirty] = useState(false)
  if (section === 'connections' && !connectionsVisited) setConnectionsVisited(true)
  useUnsavedChanges(connectionsDirty, functionApp.name)
  // The entry of Connections that was open last, for the time when another section is shown.
  const [connectionItem, setConnectionItem] = useState(item)
  if (section === 'connections' && connectionItem !== item) setConnectionItem(item)
  if (section === 'configuration' && !visited) setVisited(true)
  const mayWrite = tenant.can(functionPermissions.write, { resourceGroupId })
  const mayDelete = tenant.can(functionPermissions.delete, { resourceGroupId })
  // A function that Git prepared and never configured can be deleted too.
  const canDelete =
    canEditDesiredConfiguration(mayDelete, functionApp.gitOps) && status !== 'Deleting'
  const canConfigure =
    canEditDesiredConfiguration(mayWrite, functionApp.gitOps) && status !== 'Deleting'
  // It repeats what the function has, so Git has nothing to repair and does not refuse it.
  const newest = newestRelease(functionApp, releases.resource ?? [])
  const canDeploy = mayWrite && status !== 'Deleting' && Boolean(newest)
  const dirtySections = [
    ...(configurationDirty ? ['Configuration'] : []),
    ...(connectionsDirty ? ['Connections'] : []),
  ]
  const afterWrite = async () => {
    await Promise.all([
      onRefreshAfterWrite(),
      invalidate([
        ['functions', 'inventory'],
        ['resource-groups'],
        ['overview'],
        ['operations'],
        ['health'],
        ['audit-records'],
      ]),
    ])
  }
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={functionApp.name}
      description={
        <>
          {handlerCounts &&
            `${handlersText(handlerCounts)}${handlerCounts.isActive ? '' : ` in release ${handlerCounts.revisionNumber}, which is not live`}. `}
          Resource group{' '}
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
      status={<FunctionStatus status={status} />}
      actions={
        (canDeploy || canDelete) && (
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
                  ...(canDeploy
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
                          label: 'Delete function',
                          danger: true,
                          onSelect: () => setConfirming('delete'),
                        },
                      ]
                    : []),
                ],
              },
            ]}
          />
        )
      }
      notices={
        <>
          <GitOwnershipNotice status={functionApp.gitOps} />
          {failure && (
            <Notice tone="error">
              {failure} The function shown may be out of date.{' '}
              <Button onClick={() => void onRefresh()}>Try again</Button>
            </Notice>
          )}
          {status === 'Deleting' && (
            <Notice>This function is being deleted. Wait for the cleanup to complete.</Notice>
          )}
          {tenant.can(resourceDeploymentPermissions.read, { resourceGroupId }) && (
            <DeploymentProblem id={id} resourceGroupId={resourceGroupId} changing={changing} />
          )}
          {/* The list on Deployments says it itself. */}
          {releases.failure && section !== 'deployments' && (
            <Notice tone="error">
              The releases could not be read. {releases.failure}{' '}
              {releases.resource
                ? 'What the page says about them may be out of date. '
                : 'The page cannot say if the newest one failed. '}
              <Button onClick={() => void releases.refresh()}>Try again</Button>
            </Notice>
          )}
          {status !== 'Deleting' && (
            <ReleaseProblem
              releases={releases.resource}
              live={servingRelease(details)?.revisionNumber}
              settingsHref={
                canConfigure && section !== 'configuration'
                  ? navigation.resourceHref({
                      resourceTypeId: functionType,
                      resourceId: functionApp.id,
                      section: 'configuration',
                    })
                  : undefined
              }
            />
          )}
        </>
      }
      section={section}
      sections={functionSections.map((item) =>
        item.id === 'configuration'
          ? { ...item, dirty: configurationDirty }
          : item.id === 'connections'
            ? { ...item, dirty: connectionsDirty }
            : item,
      )}
    >
      {section === 'overview' && (
        <FunctionOverview details={details} releases={releases} onRefresh={onRefresh} />
      )}
      {section === 'runs' && (
        <FunctionRuns app={functionApp} releases={releases.resource} onRefresh={onRefresh} />
      )}
      {section === 'deployments' && (
        <FunctionDeployments releases={releases} serving={Boolean(servingRelease(details))} />
      )}
      {/* Stays mounted, so a draft survives a look at another section. */}
      {visited && releases.resource && (
        <div hidden={section !== 'configuration'}>
          <FunctionConfiguration
            details={details}
            releases={releases.resource}
            active={section === 'configuration'}
            mayWrite={mayWrite}
            canConfigure={canConfigure}
            onDirtyChange={setConfigurationDirty}
            onRefresh={() => Promise.all([onRefresh(), releases.refresh()])}
            onSaved={afterWrite}
          />
        </div>
      )}
      {section === 'configuration' && !releases.resource && !releases.failure && (
        <p>Loading the settings…</p>
      )}
      {/* Stays mounted, so a form and a disconnection that waits for a release survive a look at another section. */}
      {connectionsVisited && releases.resource && (
        <div hidden={section !== 'connections'}>
          <FunctionConnections
            details={details}
            releases={releases.resource}
            item={connectionItem}
            active={section === 'connections'}
            mayWrite={mayWrite}
            canConfigure={canConfigure}
            onDirtyChange={setConnectionsDirty}
            onChanged={async () => {
              await Promise.all([afterWrite(), releases.refreshAfterWrite()])
            }}
          />
        </div>
      )}
      {section === 'connections' && !releases.resource && !releases.failure && (
        <p>Loading the connections…</p>
      )}
      {section === 'activity' && (
        <ResourceActivity
          resourceType={functionType}
          resourceId={id}
          resourceGroupId={resourceGroupId}
        />
      )}
      {confirming === 'deploy' && canDeploy && newest && (
        <DeployAgainQuestion
          app={functionApp}
          newest={newest}
          live={servingRelease(details)}
          unsaved={
            dirtySections.length > 0 && (
              <p>
                It uses the saved settings. The unsaved changes on {dirtySections.join(' and ')} are
                not part of it and stay there.
              </p>
            )
          }
          onClose={() => setConfirming(null)}
          onAccepted={() => Promise.all([afterWrite(), releases.refreshAfterWrite()])}
          onRefused={() => Promise.all([onRefreshAfterWrite(), releases.refreshAfterWrite()])}
        />
      )}
      {confirming === 'delete' && canDelete && (
        <FunctionDeletionDialog
          app={functionApp}
          scopeKey={`${identity}:${id}:${mayDelete}`}
          onClose={() => setConfirming(null)}
          onDeleted={afterWrite}
          onRefused={onRefreshAfterWrite}
        />
      )}
    </ResourcePage>
  )
}

/** Why the function may not answer although its release is live. */
function DeploymentProblem({
  id,
  resourceGroupId,
  changing,
}: {
  id: string
  resourceGroupId: string
  changing: boolean
}) {
  const { api, tenant } = useAppServices()
  const { credential, identity } = useApiScope(api)
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'deployment', id],
    interval: 20000,
    resourceGroupId,
    load: (signal) =>
      fetchResourceDeploymentSet(api.baseUrl, functionType, id, credential(), api.tenantId, signal),
  })
  const placement = read.resource?.[0]
  useVisibleRefresh(changing || Boolean(placement && isUnsettled(placement)), read.refresh, 2500)
  const mayRetry = tenant.can(resourceDeploymentPermissions.write, { resourceGroupId })
  const mutation = useScopedMutation(`${identity}:${id}:${mayRetry}`)
  const retryDeployment = useDeploymentRetry()
  return (
    <>
      {read.failure && (
        <Notice tone="error">
          The state of the deployment could not be read. {read.failure}{' '}
          <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      {placement && (
        <PlacementFailure
          placement={placement}
          newAttempt="A new release starts a new attempt."
          retryLabel="Retry deployment"
          busy={mutation.busy}
          onRetry={
            mayRetry
              ? () =>
                  void mutation
                    .run(
                      (signal) => retryDeployment(placement.deploymentId, placement, signal),
                      async () => {
                        await read.refreshAfterWrite()
                      },
                    )
                    .catch(() => {})
              : undefined
          }
        />
      )}
      {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
    </>
  )
}
